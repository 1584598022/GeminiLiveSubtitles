using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using GeminiLiveSubtitles.Models;

namespace GeminiLiveSubtitles.Services;

public sealed class GeminiLiveClient : IDisposable
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private AppConfig _config = new();
    private string? _resumptionHandle;
    private bool _isSetupComplete;
    private bool _shouldRun;
    private int _reconnectAttempts;

    public bool IsConnected => _ws?.State == WebSocketState.Open && _isSetupComplete;

    public event Action<string, string>? StatusChanged; // (state: "connected"|"connecting"|"error"|"stopped", message)
    public event Action<string>? InputTranscriptDelta;
    public event Action<string>? OutputTranslationDelta;
    public event Action? TurnCompleted;

    public async Task StartAsync(AppConfig config)
    {
        await StopAsync();
        _config = config;
        _shouldRun = true;
        _reconnectAttempts = 0;
        _resumptionHandle = null;
        _cts = new CancellationTokenSource();

        _ = Task.Run(() => RunConnectionLoopAsync(_cts.Token));
    }

    private async Task RunConnectionLoopAsync(CancellationToken ct)
    {
        while (_shouldRun && !ct.IsCancellationRequested)
        {
            try
            {
                await ConnectOnceAsync(ct);
                _reconnectAttempts = 0;
                await ReceiveLoopAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!_shouldRun || ct.IsCancellationRequested) break;
                _isSetupComplete = false;
                _reconnectAttempts++;
                int delaySec = Math.Min(10, 2 * _reconnectAttempts);
                StatusChanged?.Invoke("error", $"连接断开，{delaySec}秒后重连: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(delaySec), ct); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                _isSetupComplete = false;
                try { _ws?.Dispose(); } catch { }
                _ws = null;
            }

            if (_shouldRun && !ct.IsCancellationRequested)
            {
                StatusChanged?.Invoke("connecting", "正在自动重连...");
                try { await Task.Delay(1200, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
            throw new InvalidOperationException("未配置 Gemini API Key，请点击右上角设置填写。");

        StatusChanged?.Invoke("connecting", "正在连接 Gemini Live...");

        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        if (!string.IsNullOrWhiteSpace(_config.ProxyUrl))
        {
            _ws.Options.Proxy = new WebProxy(_config.ProxyUrl.Trim());
        }

        string apiKey = Uri.EscapeDataString(_config.ApiKey.Trim());
        var uri = new Uri($"wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1alpha.GenerativeService.BidiGenerateContent?key={apiKey}");

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));
        await _ws.ConnectAsync(uri, connectCts.Token);

        string modelName = _config.Model.Trim();
        if (!modelName.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            modelName = "models/" + modelName;

        string targetLang = string.IsNullOrWhiteSpace(_config.TargetLanguage) ? "简体中文" : _config.TargetLanguage;
        string systemPrompt = BuildSystemPrompt(targetLang);
        string speechLangCode = MapSpeechLanguageCode(targetLang);

        var setupObj = new Dictionary<string, object>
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
            }
        };

        if (!string.IsNullOrWhiteSpace(_resumptionHandle))
        {
            setupObj["sessionResumption"] = new Dictionary<string, object>
            {
                ["handle"] = _resumptionHandle
            };
        }
        else
        {
            setupObj["sessionResumption"] = new Dictionary<string, object>();
        }

        var payload = JsonSerializer.Serialize(new Dictionary<string, object> { ["setup"] = setupObj });
        await SendTextRawAsync(payload, ct);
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
        "简体中文" => "Translate all speech into Simplified Chinese (zh-CN).",
        "繁體中文" => "Translate all speech into Traditional Chinese (zh-TW).",
        "日本語" => "Translate all speech into Japanese (ja-JP).",
        "한국어" => "Translate all speech into Korean (ko-KR).",
        "English" => "Translate all speech into English (en-US).",
        _ => $"Translate all speech into {targetLang}."
    };

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[65536];
        using var ms = new MemoryStream();

        while (_ws != null && _ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await _ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    string reason = _ws.CloseStatusDescription ?? "";
                    if (!string.IsNullOrWhiteSpace(reason))
                        throw new Exception($"服务端断开 ({_ws.CloseStatus}): {reason}");
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (ms.Length == 0) continue;
            string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            HandleServerJson(json);
        }
    }

    private void HandleServerJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("setupComplete", out _))
            {
                _isSetupComplete = true;
                StatusChanged?.Invoke("connected", $"实时多语种监听中 → {_config.TargetLanguage}");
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
        if (!IsConnected || _ws == null || _cts == null || _cts.IsCancellationRequested) return;
        try
        {
            string b64 = Convert.ToBase64String(pcmBytes);
            string json = $"{{\"realtimeInput\":{{\"audio\":{{\"mimeType\":\"audio/pcm;rate=16000\",\"data\":\"{b64}\"}}}}}}";
            await SendTextRawAsync(json, _cts.Token);
        }
        catch { }
    }

    private async Task SendTextRawAsync(string text, CancellationToken ct)
    {
        if (_ws == null || _ws.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws != null && _ws.State == WebSocketState.Open)
                await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task StopAsync()
    {
        _shouldRun = false;
        _isSetupComplete = false;
        if (_cts != null)
        {
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
            _cts = null;
        }
        if (_ws != null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "User stopped", CancellationToken.None);
            }
            catch { }
            try { _ws.Dispose(); } catch { }
            _ws = null;
        }
        StatusChanged?.Invoke("stopped", "已暂停");
    }

    public void Dispose()
    {
        _shouldRun = false;
        try { _cts?.Cancel(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _sendLock.Dispose();
    }
}
