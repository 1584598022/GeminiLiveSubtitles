using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using GeminiLiveSubtitles.Models;

namespace GeminiLiveSubtitles.Services;

public sealed class TextTranslatorService : IDisposable
{
    private HttpClient? _http;
    private Channel<string>? _queue;
    private CancellationTokenSource? _cts;
    private AppConfig _config = new();
    private readonly Queue<(string Src, string Dst)> _recentContext = new();

    public event Action<string>? TranslationReady;
    public event Action<string>? ErrorOccurred;

    public void Start(AppConfig config)
    {
        Stop();
        _config = new AppConfig
        {
            ApiKey = config.ApiKey,
            ApiBaseUrl = config.ApiBaseUrl,
            ProxyUrl = config.ProxyUrl,
            TextTranslateModel = config.TextTranslateModel,
            TargetLanguage = config.TargetLanguage
        };
        _recentContext.Clear();

        var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(3),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli
        };
        if (!string.IsNullOrWhiteSpace(_config.ProxyUrl))
            handler.Proxy = new WebProxy(_config.ProxyUrl.Trim());

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey.Trim());

        _queue = Channel.CreateUnbounded<string>();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => ProcessQueueAsync(token));
    }

    public void Enqueue(string sourceText)
    {
        if (string.IsNullOrWhiteSpace(sourceText)) return;
        _queue?.Writer.TryWrite(sourceText.Trim());
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        if (_queue == null) return;
        try
        {
            await foreach (var first in _queue.Reader.ReadAllAsync(ct))
            {
                // Coalesce any segments that arrived while the previous HTTP request was in flight
                string src = first;
                if (_queue.Reader.TryPeek(out _))
                {
                    var sb = new StringBuilder(first);
                    while (_queue.Reader.TryRead(out var more))
                    {
                        if (sb.Length > 0 && more.Length > 0) sb.Append(' ');
                        sb.Append(more);
                    }
                    src = sb.ToString();
                }

                string? translated = await TranslateOnceAsync(src, ct);
                if (!string.IsNullOrWhiteSpace(translated) && !ct.IsCancellationRequested)
                {
                    _recentContext.Enqueue((src, translated));
                    while (_recentContext.Count > 2)
                        _recentContext.Dequeue();

                    TranslationReady?.Invoke(translated);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<string?> TranslateOnceAsync(string text, CancellationToken ct)
    {
        if (_http == null || string.IsNullOrWhiteSpace(_config.ApiKey)) return null;

        string targetLang = string.IsNullOrWhiteSpace(_config.TargetLanguage) ? "简体中文" : _config.TargetLanguage;
        string model = string.IsNullOrWhiteSpace(_config.TextTranslateModel) ? "gemini-2.5-flash-lite" : _config.TextTranslateModel.Trim();

        string systemPrompt =
            $"You are a real-time subtitle translator. The input may contain mixed languages (code-switching across Chinese, English, Japanese, Korean, etc.).\n" +
            $"Translate the ENTIRE meaning accurately and naturally into {targetLang}.\n" +
            $"Rules:\n" +
            $"1. Output ONLY the {targetLang} subtitle text in one line, no explanations, no quotes, no extra commentary.\n" +
            $"2. Never switch to another language. Even if parts of the input are already in {targetLang}, weave everything into natural {targetLang}.\n" +
            $"3. Do not answer questions; only translate.";

        var messages = new List<object>
        {
            new { role = "system", content = systemPrompt }
        };

        foreach (var (prevSrc, prevDst) in _recentContext)
        {
            messages.Add(new { role = "user", content = prevSrc });
            messages.Add(new { role = "assistant", content = prevDst });
        }

        messages.Add(new { role = "user", content = text });

        var reqBody = JsonSerializer.Serialize(new
        {
            model,
            messages,
            temperature = 0.2,
            max_tokens = 180,
            stream = false
        });

        try
        {
            string httpOrigin = string.IsNullOrWhiteSpace(_config.ApiBaseUrl)
                ? "https://generativelanguage.googleapis.com"
                : _config.ApiBaseUrl.Trim().TrimEnd('/');
            if (!httpOrigin.Contains("://", StringComparison.Ordinal))
                httpOrigin = "https://" + httpOrigin;

            using var content = new StringContent(reqBody, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{httpOrigin}/v1beta/openai/chat/completions", content, ct);
            if (!resp.IsSuccessStatusCode)
            {
                ErrorOccurred?.Invoke($"翻译请求失败: HTTP {(int)resp.StatusCode}");
                return null;
            }

            await using var respStream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(respStream, cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var contentProp))
            {
                return contentProp.GetString()?.Trim();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"翻译超时或失败: {ex.Message}");
        }

        return null;
    }

    public void Stop()
    {
        try { _queue?.Writer.TryComplete(); } catch { }
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        try { _http?.Dispose(); } catch { }
        _queue = null;
        _cts = null;
        _http = null;
        _recentContext.Clear();
    }

    public void Dispose() => Stop();
}
