using System.Buffers;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using GeminiLiveSubtitles.Models;

namespace GeminiLiveSubtitles.Services;

public sealed class GeminiLiveClient : IDisposable
{
    // Fast UTF-8 markers to skip pure audio frames (~85% of server traffic) with zero string/JSON allocation
    private static readonly byte[] KeyTranscription = "Transcription"u8.ToArray();
    private static readonly byte[] KeySetupComplete = "setupComplete"u8.ToArray();
    private static readonly byte[] KeyResumption = "sessionResumptionUpdate"u8.ToArray();
    private static readonly byte[] KeyTurnComplete = "turnComplete"u8.ToArray();
    private static readonly byte[] KeyGenComplete = "generationComplete"u8.ToArray();

    private static readonly byte[] AudioJsonPrefix = "{\"realtimeInput\":{\"audio\":{\"mimeType\":\"audio/pcm;rate=16000\",\"data\":\""u8.ToArray();
    private static readonly byte[] AudioJsonSuffix = "\"}}}"u8.ToArray();
    private static readonly byte[] AudioStreamEndJson = "{\"realtimeInput\":{\"audioStreamEnd\":true}}"u8.ToArray();

    private readonly record struct AudioPacket(byte[] Pcm, double Rms);

    private ClientWebSocket? _activeWs;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Channel<AudioPacket>? _audioSendQueue;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private AppConfig _config = new();
    private string? _resumptionHandle;
    private bool _isSetupComplete;
    private long _sessionGen;
    private int _reconnectAttempts;

    public bool IsConnected => _activeWs?.State == WebSocketState.Open && _isSetupComplete;

    public event Action<string, string>? StatusChanged;
    public event Action<string>? InputTranscriptDelta;
    public event Action<string>? OutputTranslationDelta;
    public event Action? TurnCompleted;

    public async Task StartAsync(AppConfig config)
    {
        await StopAsync(emitStopped: false);

        long gen = Interlocked.Increment(ref _sessionGen);
        _config = CloneConfig(config);
        _reconnectAttempts = 0;
        _resumptionHandle = null;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        // Bounded drop-oldest queue (~1.2s max at 50ms chunks) so network jitter never builds lag or piles up tasks
        _audioSendQueue = Channel.CreateBounded<AudioPacket>(new BoundedChannelOptions(24)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _loopTask = Task.Run(() => RunConnectionLoopAsync(gen, _config, _audioSendQueue.Reader, token));
    }

    private static AppConfig CloneConfig(AppConfig src) => new()
    {
        ApiKey = src.ApiKey,
        ApiBaseUrl = src.ApiBaseUrl,
        ProxyUrl = src.ProxyUrl,
        TranslateMode = src.TranslateMode,
        TranscribeModel = src.TranscribeModel,
        TextTranslateModel = src.TextTranslateModel,
        Model = src.Model,
        TargetLanguage = src.TargetLanguage,
        AudioSource = src.AudioSource,
    };

    private bool IsCurrentGen(long gen) => Interlocked.Read(ref _sessionGen) == gen;

    private async Task RunConnectionLoopAsync(long gen, AppConfig cfg, ChannelReader<AudioPacket> audioReader, CancellationToken ct)
    {
        bool isDualMode = string.Equals(cfg.TranslateMode, "dual", StringComparison.OrdinalIgnoreCase);
        while (IsCurrentGen(gen) && !ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? senderTask = null;
            try
            {
                ws = await ConnectOnceAsync(gen, cfg, connCts.Token);
                _reconnectAttempts = 0;
                senderTask = Task.Run(() => AudioSendLoopAsync(gen, isDualMode, ws, audioReader, connCts.Token), connCts.Token);
                await ReceiveLoopAsync(gen, cfg, ws, connCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!IsCurrentGen(gen) || ct.IsCancellationRequested) break;
                _isSetupComplete = false;
                _reconnectAttempts++;
                int delaySec = Math.Min(10, 2 * _reconnectAttempts);
                StatusChanged?.Invoke("error", $"连接断开，{delaySec}秒后重连: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(delaySec), ct); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                try { connCts.Cancel(); } catch { }
                if (senderTask != null)
                {
                    try { await Task.WhenAny(senderTask, Task.Delay(300)); } catch { }
                }
                if (ReferenceEquals(_activeWs, ws))
                {
                    _isSetupComplete = false;
                    _activeWs = null;
                }
                try { ws?.Dispose(); } catch { }
            }

            if (IsCurrentGen(gen) && !ct.IsCancellationRequested)
            {
                StatusChanged?.Invoke("connecting", "正在自动重连...");
                try { await Task.Delay(1200, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task AudioSendLoopAsync(long gen, bool isDualMode, ClientWebSocket ws, ChannelReader<AudioPacket> reader, CancellationToken ct)
    {
        // Reusable UTF-8 send buffer for PCM -> Base64 JSON without string allocation
        byte[] sendBuf = ArrayPool<byte>.Shared.Rent(8192);
        int activeChunksSinceFlush = 0;
        double speechRmsEma = 0.015;
        try
        {
            await foreach (var pkt in reader.ReadAllAsync(ct))
            {
                if (!IsCurrentGen(gen) || ws.State != WebSocketState.Open) break;
                if (!_isSetupComplete) continue;

                byte[] pcm = pkt.Pcm;
                int maxB64 = ((pcm.Length + 2) / 3) * 4;
                int needed = AudioJsonPrefix.Length + maxB64 + AudioJsonSuffix.Length;
                if (sendBuf.Length < needed)
                {
                    ArrayPool<byte>.Shared.Return(sendBuf);
                    sendBuf = ArrayPool<byte>.Shared.Rent(needed);
                }

                Buffer.BlockCopy(AudioJsonPrefix, 0, sendBuf, 0, AudioJsonPrefix.Length);
                if (System.Buffers.Text.Base64.EncodeToUtf8(pcm, sendBuf.AsSpan(AudioJsonPrefix.Length), out _, out int b64Written) != OperationStatus.Done)
                    continue;
                Buffer.BlockCopy(AudioJsonSuffix, 0, sendBuf, AudioJsonPrefix.Length + b64Written, AudioJsonSuffix.Length);
                int totalLen = AudioJsonPrefix.Length + b64Written + AudioJsonSuffix.Length;

                // In dual mode (gemini-transcribe-live-1), utterance-only VAD waits until long silence.
                // Flushing with audioStreamEnd at natural energy dips (~0.9-1.4s) yields continuous 1s streaming without barge-in drops.
                bool shouldFlushDual = false;
                if (isDualMode)
                {
                    double rms = pkt.Rms;
                    if (rms >= 0.0012)
                    {
                        activeChunksSinceFlush++;
                        speechRmsEma = speechRmsEma * 0.75 + rms * 0.25;

                        if (activeChunksSinceFlush >= 28)
                        {
                            // Hard 1.4s cap during rapid nonstop speech (28 * 50ms)
                            shouldFlushDual = true;
                        }
                        else if (activeChunksSinceFlush >= 18 && rms < speechRmsEma * 0.45)
                        {
                            // Brief micro-pause / word boundary after >=0.9s of speech (18 * 50ms)
                            shouldFlushDual = true;
                        }
                    }
                    else if (activeChunksSinceFlush >= 6)
                    {
                        // Speaker paused after >=0.3s of speech (6 * 50ms): flush immediately
                        shouldFlushDual = true;
                    }
                }

                await _sendLock.WaitAsync(ct);
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        await ws.SendAsync(sendBuf.AsMemory(0, totalLen), WebSocketMessageType.Text, true, ct);
                        if (shouldFlushDual)
                        {
                            await ws.SendAsync(AudioStreamEndJson, WebSocketMessageType.Text, true, ct);
                            activeChunksSinceFlush = 0;
                        }
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(sendBuf);
        }
    }

    private async Task<ClientWebSocket> ConnectOnceAsync(long gen, AppConfig cfg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            throw new InvalidOperationException("未配置 Gemini API Key，请点击右上角设置填写。");

        if (IsCurrentGen(gen))
            StatusChanged?.Invoke("connecting", "正在连接 Gemini Live...");

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        if (!string.IsNullOrWhiteSpace(cfg.ProxyUrl))
            ws.Options.Proxy = new WebProxy(cfg.ProxyUrl.Trim());

        string apiKey = Uri.EscapeDataString(cfg.ApiKey.Trim());
        string wsOrigin = BuildWsOrigin(cfg.ApiBaseUrl);
        var uri = new Uri($"{wsOrigin}/ws/google.ai.generativelanguage.v1alpha.GenerativeService.BidiGenerateContent?key={apiKey}");

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));
        await ws.ConnectAsync(uri, connectCts.Token);

        if (!IsCurrentGen(gen) || ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw new OperationCanceledException();
        }

        _activeWs = ws;

        bool isDualMode = string.Equals(cfg.TranslateMode, "dual", StringComparison.OrdinalIgnoreCase);
        string rawModel = isDualMode
            ? (string.IsNullOrWhiteSpace(cfg.TranscribeModel) ? "gemini-transcribe-live-1" : cfg.TranscribeModel.Trim())
            : (string.IsNullOrWhiteSpace(cfg.Model) ? "gemini-4-live-translate" : cfg.Model.Trim());
        string modelName = rawModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? rawModel
            : "models/" + rawModel;

        Dictionary<string, object> setupObj;
        if (isDualMode)
        {
            setupObj = new Dictionary<string, object>
            {
                ["model"] = modelName,
                ["generationConfig"] = new Dictionary<string, object>
                {
                    ["responseModalities"] = new[] { "TEXT" }
                },
                ["inputAudioTranscription"] = new Dictionary<string, object>(),
                ["realtimeInputConfig"] = new Dictionary<string, object>
                {
                    ["automaticActivityDetection"] = new Dictionary<string, object>
                    {
                        ["startOfSpeechSensitivity"] = "START_SENSITIVITY_HIGH",
                        ["endOfSpeechSensitivity"] = "END_SENSITIVITY_HIGH",
                        ["silenceDurationMs"] = 250
                    }
                },
                ["contextWindowCompression"] = new Dictionary<string, object>
                {
                    ["slidingWindow"] = new Dictionary<string, object>()
                },
                ["sessionResumption"] = !string.IsNullOrWhiteSpace(_resumptionHandle)
                    ? new Dictionary<string, object> { ["handle"] = _resumptionHandle }
                    : new Dictionary<string, object>()
            };
        }
        else
        {
            string targetLang = string.IsNullOrWhiteSpace(cfg.TargetLanguage) ? "简体中文" : cfg.TargetLanguage;
            string systemPrompt = BuildSystemPrompt(targetLang);
            string speechLangCode = MapSpeechLanguageCode(targetLang);

            setupObj = new Dictionary<string, object>
            {
                ["model"] = modelName,
                ["generationConfig"] = new Dictionary<string, object>
                {
                    ["responseModalities"] = new[] { "AUDIO" },
                    ["temperature"] = 0.2,
                    ["speechConfig"] = new Dictionary<string, object>
                    {
                        ["languageCode"] = speechLangCode
                    }
                },
                ["systemInstruction"] = new Dictionary<string, object>
                {
                    ["parts"] = new[] { new Dictionary<string, string> { ["text"] = systemPrompt } }
                },
                ["inputAudioTranscription"] = new Dictionary<string, object>(),
                ["outputAudioTranscription"] = new Dictionary<string, object>(),
                ["contextWindowCompression"] = new Dictionary<string, object>
                {
                    ["slidingWindow"] = new Dictionary<string, object>()
                },
                ["sessionResumption"] = !string.IsNullOrWhiteSpace(_resumptionHandle)
                    ? new Dictionary<string, object> { ["handle"] = _resumptionHandle }
                    : new Dictionary<string, object>()
            };
        }

        byte[] setupBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["setup"] = setupObj });
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(setupBytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
        return ws;
    }

    private static string BuildWsOrigin(string? apiBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(apiBaseUrl))
            return "wss://generativelanguage.googleapis.com";

        string raw = apiBaseUrl.Trim().TrimEnd('/');
        if (!raw.Contains("://", StringComparison.Ordinal))
            raw = "https://" + raw;

        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "wss://" + raw["https://".Length..];
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "ws://" + raw["http://".Length..];
        return raw;
    }

    private static string MapSpeechLanguageCode(string targetLang) => targetLang switch
    {
        "简体中文" => "cmn-CN",
        "繁體中文" => "cmn-TW",
        "English" => "en-US",
        "日本語" => "ja-JP",
        "한국어" => "ko-KR",
        _ => "cmn-CN"
    };

    private static string BuildSystemPrompt(string targetLang) => targetLang switch
    {
        "简体中文" => "Simultaneous movie subtitle interpreter: translate all speech into natural, fluent Simplified Chinese (zh-CN), keeping technical terms accurate and dropping fillers. Output ONLY Simplified Chinese, never English.",
        "繁體中文" => "Simultaneous movie subtitle interpreter: translate all speech into natural, fluent Traditional Chinese (zh-TW), keeping technical terms accurate and dropping fillers. Output ONLY Traditional Chinese, never English.",
        "日本語" => "Simultaneous movie subtitle interpreter: translate all speech into natural, fluent Japanese (ja-JP), keeping technical terms accurate and dropping fillers. Output ONLY Japanese, never English.",
        "한국어" => "Simultaneous movie subtitle interpreter: translate all speech into natural, fluent Korean (ko-KR), keeping technical terms accurate and dropping fillers. Output ONLY Korean, never English.",
        "English" => "Simultaneous movie subtitle interpreter: translate all speech into natural, fluent English (en-US), keeping technical terms accurate and dropping fillers. Output ONLY English.",
        _ => $"Simultaneous movie subtitle interpreter: translate all speech into natural, fluent {targetLang}. Output ONLY {targetLang}."
    };

    private async Task ReceiveLoopAsync(long gen, AppConfig cfg, ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var ms = new MemoryStream(65536);
        try
        {
            while (ws.State == WebSocketState.Open && IsCurrentGen(gen) && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        string reason = ws.CloseStatusDescription ?? "";
                        if (!string.IsNullOrWhiteSpace(reason))
                            throw new Exception($"服务端断开 ({ws.CloseStatus}): {reason}");
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                int len = (int)ms.Length;
                if (len == 0 || !IsCurrentGen(gen)) continue;

                // Fast-path skip: pure audio-only server frames contain none of our metadata/transcription keys
                if (!HasRelevantServerField(ms.GetBuffer(), len))
                    continue;

                HandleServerUtf8Json(gen, cfg, ms.GetBuffer().AsMemory(0, len));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool HasRelevantServerField(byte[] data, int len)
    {
        ReadOnlySpan<byte> utf8Span = data.AsSpan(0, len);
        return utf8Span.IndexOf(KeyTranscription) >= 0 ||
               utf8Span.IndexOf(KeySetupComplete) >= 0 ||
               utf8Span.IndexOf(KeyResumption) >= 0 ||
               utf8Span.IndexOf(KeyTurnComplete) >= 0 ||
               utf8Span.IndexOf(KeyGenComplete) >= 0;
    }

    private void HandleServerUtf8Json(long gen, AppConfig cfg, ReadOnlyMemory<byte> utf8Json)
    {
        if (!IsCurrentGen(gen)) return;

        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            var root = doc.RootElement;

            if (root.TryGetProperty("setupComplete", out _))
            {
                _isSetupComplete = true;
                StatusChanged?.Invoke("connected", $"实时多语种监听中 → {cfg.TargetLanguage}");
                return;
            }

            if (root.TryGetProperty("sessionResumptionUpdate", out var resume) &&
                resume.TryGetProperty("newHandle", out var handleProp))
            {
                var h = handleProp.GetString();
                if (!string.IsNullOrWhiteSpace(h)) _resumptionHandle = h;
            }

            if (root.TryGetProperty("serverContent", out var sc))
            {
                if (sc.TryGetProperty("inputTranscription", out var inTrans) &&
                    inTrans.TryGetProperty("text", out var inText))
                {
                    var txt = inText.GetString();
                    if (!string.IsNullOrEmpty(txt))
                        InputTranscriptDelta?.Invoke(txt);
                }

                if (sc.TryGetProperty("outputTranscription", out var outTrans) &&
                    outTrans.TryGetProperty("text", out var outText))
                {
                    var txt = outText.GetString();
                    if (!string.IsNullOrEmpty(txt))
                        OutputTranslationDelta?.Invoke(txt);
                }

                if ((sc.TryGetProperty("turnComplete", out var tc) && tc.ValueKind == JsonValueKind.True) ||
                    (sc.TryGetProperty("generationComplete", out var gc) && gc.ValueKind == JsonValueKind.True))
                {
                    TurnCompleted?.Invoke();
                }
            }
        }
        catch { }
    }

    public void EnqueueAudioPcm16k(byte[] pcmBytes, double rms = 0.02)
    {
        if (!_isSetupComplete) return;
        _audioSendQueue?.Writer.TryWrite(new AudioPacket(pcmBytes, rms));
    }

    public Task StopAsync() => StopAsync(emitStopped: true);

    private async Task StopAsync(bool emitStopped)
    {
        Interlocked.Increment(ref _sessionGen);
        _isSetupComplete = false;
        _resumptionHandle = null;

        try { _audioSendQueue?.Writer.TryComplete(); } catch { }
        _audioSendQueue = null;

        var oldCts = _cts;
        _cts = null;
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
        }

        var oldWs = _activeWs;
        _activeWs = null;
        if (oldWs != null)
        {
            try
            {
                if (oldWs.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await oldWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopped", closeCts.Token);
                }
            }
            catch { }
            try { oldWs.Dispose(); } catch { }
        }

        var oldTask = _loopTask;
        _loopTask = null;
        if (oldTask != null)
        {
            try { await Task.WhenAny(oldTask, Task.Delay(800)); } catch { }
        }

        try { oldCts?.Dispose(); } catch { }

        if (emitStopped)
            StatusChanged?.Invoke("stopped", "已暂停");
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _sessionGen);
        try { _audioSendQueue?.Writer.TryComplete(); } catch { }
        try { _cts?.Cancel(); } catch { }
        try { _activeWs?.Dispose(); } catch { }
        _sendLock.Dispose();
    }
}
