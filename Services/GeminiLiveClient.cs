using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GeminiLiveSubtitles.Models;

namespace GeminiLiveSubtitles.Services;

public sealed class GeminiLiveClient : IDisposable
{
    private ClientWebSocket? _activeWs;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private AppConfig _config = new();
    private string? _resumptionHandle;
    private bool _isSetupComplete;
    private long _sessionGen;
    private int _reconnectAttempts;

    public bool IsConnected => _activeWs?.State == WebSocketState.Open && _isSetupComplete;

    public event Action<string, string>? StatusChanged; // (state: "connected"|"connecting"|"error"|"stopped", message)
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

        _loopTask = Task.Run(() => RunConnectionLoopAsync(gen, _config, token));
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

    private async Task RunConnectionLoopAsync(long gen, AppConfig cfg, CancellationToken ct)
    {
        while (IsCurrentGen(gen) && !ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            try
            {
                ws = await ConnectOnceAsync(gen, cfg, ct);
                _reconnectAttempts = 0;
                await ReceiveLoopAsync(gen, cfg, ws, ct);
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

    private async Task<ClientWebSocket> ConnectOnceAsync(long gen, AppConfig cfg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            throw new InvalidOperationException("未配置 Gemini API Key，请点击右上角设置填写。");

        if (IsCurrentGen(gen))
            StatusChanged?.Invoke("connecting", "正在连接 Gemini Live...");

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        if (!string.IsNullOrWhiteSpace(cfg.ProxyUrl))
        {
            ws.Options.Proxy = new WebProxy(cfg.ProxyUrl.Trim());
        }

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

        var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["setup"] = setupObj });
        await SendTextRawAsync(ws, payload, ct);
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
        "简体中文" => "Translate all speech directly into Simplified Chinese (zh-CN). Output ONLY Simplified Chinese, never English.",
        "繁體中文" => "Translate all speech directly into Traditional Chinese (zh-TW). Output ONLY Traditional Chinese, never English.",
        "日本語" => "Translate all speech directly into Japanese (ja-JP). Output ONLY Japanese, never English.",
        "한국어" => "Translate all speech directly into Korean (ko-KR). Output ONLY Korean, never English.",
        "English" => "Translate all speech directly into English (en-US). Output ONLY English.",
        _ => $"Translate all speech directly into {targetLang}. Output ONLY {targetLang}."
    };

    private async Task ReceiveLoopAsync(long gen, AppConfig cfg, ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[65536];
        using var ms = new MemoryStream();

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

            if (ms.Length == 0 || !IsCurrentGen(gen)) continue;
            string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            HandleServerJson(gen, cfg, json);
        }
    }

    private void HandleServerJson(long gen, AppConfig cfg, string json)
    {
        if (!IsCurrentGen(gen)) return;

        try
        {
            using var doc = JsonDocument.Parse(json);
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

    public async Task SendAudioPcm16kAsync(byte[] pcmBytes)
    {
        var ws = _activeWs;
        var cts = _cts;
        if (!_isSetupComplete || ws == null || ws.State != WebSocketState.Open || cts == null || cts.IsCancellationRequested)
            return;
        try
        {
            string b64 = Convert.ToBase64String(pcmBytes);
            string json = $"{{\"realtimeInput\":{{\"audio\":{{\"mimeType\":\"audio/pcm;rate=16000\",\"data\":\"{b64}\"}}}}}}";
            await SendTextRawAsync(ws, json, cts.Token);
        }
        catch { }
    }

    private async Task SendTextRawAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task StopAsync() => StopAsync(emitStopped: true);

    private async Task StopAsync(bool emitStopped)
    {
        Interlocked.Increment(ref _sessionGen);
        _isSetupComplete = false;
        _resumptionHandle = null;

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
        try { _cts?.Cancel(); } catch { }
        try { _activeWs?.Dispose(); } catch { }
        _sendLock.Dispose();
    }
}
