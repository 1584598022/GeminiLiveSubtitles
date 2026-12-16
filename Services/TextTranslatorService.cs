using System.IO;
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

    /// <summary>
    /// Fires incrementally as tokens stream from SSE.
    /// Second arg is true on the first token of a newly translated segment.
    /// </summary>
    public event Action<string, bool>? TranslationDelta;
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
            Timeout = TimeSpan.FromSeconds(12),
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
                // Coalesce any segments that arrived while the previous HTTP stream was in flight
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

                string? fullTranslated = await TranslateStreamingOnceAsync(src, ct);
                if (!string.IsNullOrWhiteSpace(fullTranslated) && !ct.IsCancellationRequested)
                {
                    _recentContext.Enqueue((src, fullTranslated));
                    while (_recentContext.Count > 1)
                        _recentContext.Dequeue();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<string?> TranslateStreamingOnceAsync(string text, CancellationToken ct)
    {
        if (_http == null || string.IsNullOrWhiteSpace(_config.ApiKey)) return null;

        string targetLang = string.IsNullOrWhiteSpace(_config.TargetLanguage) ? "简体中文" : _config.TargetLanguage;
        string model = string.IsNullOrWhiteSpace(_config.TextTranslateModel) ? "gemini-3.5-flash-lite" : _config.TextTranslateModel.Trim();

        // Idiom-aware movie-subtitle prompt: natural colloquial phrasing, true meaning for idioms,
        // ASR typo/homophone auto-fix, filler removal, seamless continuation, and strict zero-chatter output.
        string systemPrompt =
            $"You are a professional subtitle translator for live speech.\n" +
            $"Translate ONLY the latest user fragment into natural, idiomatic {targetLang}.\n" +
            $"Rules:\n" +
            $"- Translate idioms and phrasal verbs by true meaning, NEVER word-for-word literally (e.g. 'give it another go' -> 再试一次, 'get the ball rolling' -> 启动推进, 'shoestring budget' -> 预算极紧).\n" +
            $"- Continue smoothly from prior context without repeating it.\n" +
            $"- Silently fix ASR typos/homophones and drop spoken fillers (uh/um/you know/like/呃/那个).\n" +
            $"- Never answer questions, explain, or add quotes/labels. Output ONLY the {targetLang} translation in one line.";

        var messages = new List<object>(6)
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
            temperature = 0.15,
            max_tokens = 120,
            stream = true
        });

        try
        {
            string httpOrigin = string.IsNullOrWhiteSpace(_config.ApiBaseUrl)
                ? "https://generativelanguage.googleapis.com"
                : _config.ApiBaseUrl.Trim().TrimEnd('/');
            if (!httpOrigin.Contains("://", StringComparison.Ordinal))
                httpOrigin = "https://" + httpOrigin;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{httpOrigin}/v1beta/openai/chat/completions")
            {
                Content = new StringContent(reqBody, Encoding.UTF8, "application/json")
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                ErrorOccurred?.Invoke($"翻译请求失败: HTTP {(int)resp.StatusCode}");
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var fullBuilder = new StringBuilder();
            bool isFirstToken = true;

            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

                string payload = line.Substring(5).Trim();
                if (payload.Length == 0 || payload == "[DONE]") break;

                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
                    {
                        var choice = choices[0];
                        string? piece = null;
                        if (choice.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var dc))
                            piece = dc.GetString();
                        else if (choice.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var mc))
                            piece = mc.GetString();

                        if (!string.IsNullOrEmpty(piece))
                        {
                            string cleaned = piece.Replace("\r", "").Replace("\n", " ");
                            if (isFirstToken)
                                cleaned = cleaned.TrimStart();

                            if (cleaned.Length > 0)
                            {
                                fullBuilder.Append(cleaned);
                                TranslationDelta?.Invoke(cleaned, isFirstToken);
                                isFirstToken = false;
                            }
                        }
                    }
                }
                catch { }
            }

            return fullBuilder.ToString().Trim();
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
