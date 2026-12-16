using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GeminiLiveSubtitles.Models;
using GeminiLiveSubtitles.Services;
using GeminiLiveSubtitles.Utils;

namespace GeminiLiveSubtitles;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly AudioCaptureService _audio = new();
    private readonly GeminiLiveClient _gemini = new();
    private readonly TextTranslatorService _textTranslator = new();
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _resizeDebounceTimer;
    private readonly DispatcherTimer _subtitleFadeTimer;

    private readonly StringBuilder _currentInput = new();
    private readonly StringBuilder _currentOutput = new();
    private readonly List<string> _origSentences = new();
    private readonly List<string> _transSentences = new();
    private bool _origSentenceClosed = true;
    private bool _transSentenceClosed = true;
    private bool _showPrevTransAnchor;
    private DateTime _lastOrigDeltaAt = DateTime.MinValue;
    private DateTime _lastTransDeltaAt = DateTime.MinValue;
    private int _origSentenceBack;
    private int _transSentenceBack;
    private int _origScrollLinesBack;
    private int _maxOrigScrollLinesBack;
    private int _scrollLinesBack;
    private int _maxScrollLinesBack;
    private bool _turnEnded = true;
    private bool _isRunning;
    private bool _isHoverUiVisible;

    private bool IsMovieStyle => !string.Equals(_config.SubtitleStyle, "scroll", StringComparison.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();
        _config = AppConfig.Load();

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!IsMouseOver && !LangPopup.IsOpen)
                SetChromeVisible(false);
        };

        _resizeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _resizeDebounceTimer.Tick += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            RefreshDisplayedSubtitles();
        };

        _subtitleFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.0) };
        _subtitleFadeTimer.Tick += (_, _) =>
        {
            _subtitleFadeTimer.Stop();
            if (!IsMovieStyle || !_isRunning || IsMouseOver || LangPopup.IsOpen) return;
            if (_origSentenceBack > 0 || _transSentenceBack > 0) return;

            _origSentenceClosed = true;
            _transSentenceClosed = true;
            _showPrevTransAnchor = false;
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(380))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            SubtitleArea.BeginAnimation(OpacityProperty, fadeOut);
        };

        SourceInitialized += (_, _) => ApplyCaptureProtection();
        SizeChanged += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            _resizeDebounceTimer.Start();
        };

        RestoreWindowBounds();
        ApplyVisualConfig();
        WireEvents();

        // Briefly show minimal chrome on startup for 2.2s so user knows where the bar sits, then fade to pure subtitles
        SetChromeVisible(true);
        var startupFade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        startupFade.Tick += (_, _) =>
        {
            startupFade.Stop();
            if (!IsMouseOver && !LangPopup.IsOpen)
                SetChromeVisible(false);
        };
        startupFade.Start();

        Loaded += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_config.ApiKey))
            {
                await StartTranslationAsync();
            }
            else
            {
                StartStopBtn.Content = "开始";
                SetChromeVisible(true);
                TranslatedText.Text = "鼠标悬停点「设置」填入 Gemini API Key";
            }
        };
    }

    private void WireEvents()
    {
        _audio.PcmChunkReady += (pcm, rms) =>
        {
            _gemini.EnqueueAudioPcm16k(pcm, rms);
        };

        _audio.ErrorOccurred += msg =>
        {
            Dispatcher.BeginInvoke(() => SetStatus("error", msg));
        };

        _gemini.StatusChanged += (state, msg) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                string modeLabel = _config.TranslateMode == "dual" ? "混说" : "同传";
                string shortMsg = state switch
                {
                    "connected" => $"{modeLabel} · {_config.TargetLanguage}",
                    "connecting" => "连接中...",
                    "stopped" => "已暂停",
                    _ => msg
                };
                SetStatus(state, shortMsg);
                if (state == "connected" && string.IsNullOrEmpty(_currentOutput.ToString()))
                    TranslatedText.Text = "";
            });
        };

        _gemini.InputTranscriptDelta += delta =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                string cleaned = CleanControlTokens(delta);
                if (string.IsNullOrEmpty(cleaned)) return;

                WakeSubtitles();

                if (_config.TranslateMode == "dual")
                {
                    if (_currentInput.Length > 0 && NeedsSpaceBetween(_currentInput[^1], cleaned[0]))
                        _currentInput.Append(' ');
                    _currentInput.Append(cleaned);
                    if (_currentInput.Length > 6000)
                        _currentInput.Remove(0, _currentInput.Length - 4000);

                    bool startedNew = AppendToSentenceHistory(_origSentences, ref _origSentenceClosed, ref _lastOrigDeltaAt, cleaned, forceNew: false, out _);
                    if (startedNew && _origSentenceBack > 0)
                        _origSentenceBack = Math.Min(_origSentences.Count - 1, _origSentenceBack + 1);
                    RenderOriginalSubtitle(animateNewSentence: startedNew);

                    // Enqueue accurate mixed-language segment to streaming LLM text translator
                    _textTranslator.Enqueue(cleaned);
                    return;
                }

                if (_turnEnded && _currentInput.Length > 0 && NeedsSpaceBetween(_currentInput[^1], cleaned[0]))
                    _currentInput.Append(' ');
                _turnEnded = false;
                _currentInput.Append(cleaned);

                if (_currentInput.Length > 6000)
                    _currentInput.Remove(0, _currentInput.Length - 4000);

                bool newOrig = AppendToSentenceHistory(_origSentences, ref _origSentenceClosed, ref _lastOrigDeltaAt, cleaned, forceNew: false, out _);
                if (newOrig && _origSentenceBack > 0)
                    _origSentenceBack = Math.Min(_origSentences.Count - 1, _origSentenceBack + 1);
                RenderOriginalSubtitle(animateNewSentence: newOrig);
            });
        };

        _textTranslator.TranslationDelta += (delta, isNewSegment) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_config.TranslateMode != "dual" || !_isRunning || string.IsNullOrEmpty(delta)) return;
                WakeSubtitles();

                if (isNewSegment && _currentOutput.Length > 0 && NeedsSpaceBetween(_currentOutput[^1], delta[0]))
                    _currentOutput.Append(' ');
                _currentOutput.Append(delta);

                if (_currentOutput.Length > 6000)
                    _currentOutput.Remove(0, _currentOutput.Length - 4000);

                bool newTrans = AppendToSentenceHistory(_transSentences, ref _transSentenceClosed, ref _lastTransDeltaAt, delta, forceNew: false, out bool hadLongPause);
                if (newTrans)
                {
                    _showPrevTransAnchor = !hadLongPause && _transSentences.Count > 1;
                    if (_transSentenceBack > 0)
                        _transSentenceBack = Math.Min(_transSentences.Count - 1, _transSentenceBack + 1);
                }
                RenderTranslatedSubtitle(animateNewSentence: newTrans);
            });
        };

        _textTranslator.ErrorOccurred += err =>
        {
            Dispatcher.BeginInvoke(() => SetStatus("error", err));
        };

        _gemini.OutputTranslationDelta += delta =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_config.TranslateMode == "dual") return;
                string cleaned = CleanControlTokens(delta);
                if (string.IsNullOrEmpty(cleaned)) return;

                WakeSubtitles();

                _turnEnded = false;
                _currentOutput.Append(cleaned);

                if (_currentOutput.Length > 6000)
                    _currentOutput.Remove(0, _currentOutput.Length - 4000);

                bool newTrans = AppendToSentenceHistory(_transSentences, ref _transSentenceClosed, ref _lastTransDeltaAt, cleaned, forceNew: false, out bool hadLongPause);
                if (newTrans)
                {
                    _showPrevTransAnchor = !hadLongPause && _transSentences.Count > 1;
                    if (_transSentenceBack > 0)
                        _transSentenceBack = Math.Min(_transSentences.Count - 1, _transSentenceBack + 1);
                }
                RenderTranslatedSubtitle(animateNewSentence: newTrans);
            });
        };

        _gemini.TurnCompleted += () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _turnEnded = true;
                // Only close a sentence on TurnCompleted if it already ended with real sentence punctuation;
                // mid-sentence breathing pauses should stay joined as one coherent sentence.
                if (_origSentences.Count > 0 && EndsWithSentenceEnd(_origSentences[^1]))
                    _origSentenceClosed = true;
                if (_transSentences.Count > 0 && EndsWithSentenceEnd(_transSentences[^1]))
                    _transSentenceClosed = true;
            });
        };
    }

    private static string CleanControlTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return Regex.Replace(text, @"\[[a-zA-Z0-9_\-]+>", "");
    }

    private static bool IsCjkChar(char c) =>
        (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3040 && c <= 0x30FF) || (c >= 0x3000 && c <= 0x303F) || (c >= 0xFF00 && c <= 0xFFEF);

    private static bool NeedsSpaceBetween(char prev, char next)
    {
        if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next)) return false;
        if (IsCjkChar(prev) && IsCjkChar(next)) return false;
        return true;
    }

    private void WakeSubtitles(bool restartFade = true)
    {
        _subtitleFadeTimer.Stop();
        SubtitleArea.BeginAnimation(OpacityProperty, null);
        SubtitleArea.Opacity = 1.0;

        if (restartFade && IsMovieStyle && _isRunning && !IsMouseOver && !LangPopup.IsOpen &&
            _origSentenceBack == 0 && _transSentenceBack == 0)
        {
            _subtitleFadeTimer.Start();
        }
    }

    private static void AnimateSentenceSwap(TextBlock tb)
    {
        var fadeIn = new DoubleAnimation(0.32, 1.0, TimeSpan.FromMilliseconds(95))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        tb.BeginAnimation(OpacityProperty, fadeIn);
    }

    private static bool IsTerminalPunctuation(char c) =>
        c is '。' or '！' or '？' or '.' or '!' or '?';

    private static bool IsDecimalOrEllipsisDot(string text, int idx)
    {
        if (text[idx] != '.') return false;
        if (idx > 0 && char.IsDigit(text[idx - 1]) && idx + 1 < text.Length && char.IsDigit(text[idx + 1]))
            return true;
        if (idx + 1 < text.Length && text[idx + 1] == '.')
            return true;
        if (idx > 0 && text[idx - 1] == '.')
            return true;
        return false;
    }

    private static List<string> SplitAtSentenceBoundaries(string incoming)
    {
        var parts = new List<string>(2);
        string normalized = incoming.Replace("\r", " ").Replace("\n", " ");
        int start = 0;

        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (!IsTerminalPunctuation(c)) continue;
            if (IsDecimalOrEllipsisDot(normalized, i)) continue;

            // Consume trailing closing quotes/brackets attached to the sentence end
            int end = i + 1;
            while (end < normalized.Length && normalized[end] is '"' or '\'' or '”' or '’' or '」' or '』' or ')' or '）')
                end++;

            string seg = normalized.Substring(start, end - start);
            if (!string.IsNullOrWhiteSpace(seg))
                parts.Add(seg);
            start = end;
            i = end - 1;
        }

        if (start < normalized.Length)
        {
            string tail = normalized.Substring(start);
            if (!string.IsNullOrWhiteSpace(tail))
                parts.Add(tail);
        }

        return parts;
    }

    private static bool EndsWithSentenceEnd(string s)
    {
        string t = s.TrimEnd();
        if (t.Length == 0) return false;
        int i = t.Length - 1;
        while (i > 0 && t[i] is '"' or '\'' or '”' or '’' or '」' or '』' or ')' or '）')
            i--;
        return IsTerminalPunctuation(t[i]) && !IsDecimalOrEllipsisDot(t, i);
    }

    private static bool IsTinyInterjection(string s)
    {
        string t = s.Trim();
        if (t.Length == 0) return true;
        int cjkCount = 0;
        foreach (char c in t)
            if (IsCjkChar(c)) cjkCount++;
        // e.g. "好的。" / "嗯。" / "Yeah." — keep attached to the immediate continuation instead of flashing alone
        return cjkCount > 0 ? t.Length <= 5 : t.Length <= 12;
    }

    private static bool AppendToSentenceHistory(
        List<string> sentences,
        ref bool sentenceClosed,
        ref DateTime lastDeltaAt,
        string incoming,
        bool forceNew,
        out bool hadLongPause)
    {
        bool startedNew = false;
        var now = DateTime.UtcNow;
        double gapSec = lastDeltaAt == DateTime.MinValue ? 0 : (now - lastDeltaAt).TotalSeconds;
        hadLongPause = lastDeltaAt != DateTime.MinValue && gapSec >= 8.0;

        // Only split an unpunctuated sentence after a genuine >=3.8s silence pause
        if (forceNew || (sentences.Count > 0 && !sentenceClosed && lastDeltaAt != DateTime.MinValue && gapSec >= 3.8))
            sentenceClosed = true;

        // If the previous "sentence" was just a tiny interjection ("好的。" / "Yeah.") and speech continues right away,
        // keep it together with the main clause so the viewer has full context.
        if (sentenceClosed && !forceNew && sentences.Count > 0 && gapSec < 1.8 && IsTinyInterjection(sentences[^1]))
            sentenceClosed = false;

        lastDeltaAt = now;

        var parts = SplitAtSentenceBoundaries(incoming);
        foreach (string rawPart in parts)
        {
            string piece = rawPart.TrimStart();
            if (piece.Length == 0) continue;

            if (sentenceClosed || sentences.Count == 0)
            {
                sentences.Add(piece);
                if (sentences.Count > 200)
                    sentences.RemoveAt(0);
                sentenceClosed = false;
                startedNew = true;
            }
            else
            {
                string prev = sentences[^1];
                string joined = prev.Length > 0 && NeedsSpaceBetween(prev[^1], piece[0])
                    ? prev + " " + piece
                    : prev + piece;
                sentences[^1] = joined;
            }

            if (EndsWithSentenceEnd(piece) && !IsTinyInterjection(sentences[^1]))
                sentenceClosed = true;
        }

        return startedNew;
    }

    private void RefreshDisplayedSubtitles()
    {
        RenderOriginalSubtitle(animateNewSentence: false);
        RenderTranslatedSubtitle(animateNewSentence: false);
    }

    private (int OrigLines, int TransLines) ComputeAdaptiveLineCounts()
    {
        double totalH = Math.Max(TranslatedText.LineHeight, SubtitleArea.ActualHeight - 8);
        double transLH = Math.Max(16, TranslatedText.LineHeight);

        if (!_config.ShowOriginal)
        {
            int tLines = Math.Max(1, (int)Math.Floor(totalH / transLH));
            return (0, tLines);
        }

        double origLH = Math.Max(14, OriginalText.LineHeight);
        double gap = 8; // margin between original and translated blocks
        double usableH = Math.Max(origLH + transLH, totalH - gap);

        // Allocate ~38% of height to original text and ~62% to translated text,
        // while always guaranteeing at least 1 full line for each and zero half-line clipping.
        int origLines = Math.Max(1, (int)Math.Floor((usableH * 0.38) / origLH));
        int transLines = Math.Max(1, (int)Math.Floor((usableH - origLines * origLH) / transLH));

        // If spare height remains after flooring transLines, give it to original lines if it fits a whole line
        double remaining = usableH - (origLines * origLH + transLines * transLH);
        if (remaining >= origLH)
            origLines += (int)Math.Floor(remaining / origLH);

        return (origLines, transLines);
    }

    private void RenderOriginalSubtitle(bool animateNewSentence = false)
    {
        if (!_config.ShowOriginal) return;

        double availW = Math.Max(200, SubtitleArea.ActualWidth - 16);
        var (origMaxLines, _) = ComputeAdaptiveLineCounts();

        if (IsMovieStyle)
        {
            if (_origSentences.Count == 0)
            {
                OriginalText.Text = "";
                _origSentenceBack = 0;
                return;
            }

            int movieOrigMaxLines = Math.Clamp(origMaxLines, 1, 2);
            bool pageFlipped = RenderMovieSentence(_origSentences, OriginalText, availW, movieOrigMaxLines, ref _origSentenceBack);
            if ((animateNewSentence || pageFlipped) && _origSentenceBack == 0)
                AnimateSentenceSwap(OriginalText);
            return;
        }

        string raw = _currentInput.ToString().Trim();
        if (string.IsNullOrEmpty(raw))
        {
            OriginalText.Text = "";
            _origScrollLinesBack = 0;
            _maxOrigScrollLinesBack = 0;
            return;
        }

        OriginalText.Text = FormatWindowWholeLines(raw, OriginalText, availW, origMaxLines, _origScrollLinesBack, out int maxBack);
        _maxOrigScrollLinesBack = maxBack;
        if (_origScrollLinesBack > _maxOrigScrollLinesBack)
            _origScrollLinesBack = _maxOrigScrollLinesBack;
    }

    private void RenderTranslatedSubtitle(bool animateNewSentence = false)
    {
        double availW = Math.Max(200, SubtitleArea.ActualWidth - 16);
        var (_, transMaxLines) = ComputeAdaptiveLineCounts();

        if (IsMovieStyle)
        {
            if (_transSentences.Count == 0)
            {
                _transSentenceBack = 0;
                PrevTranslatedText.Text = "";
                PrevTranslatedText.Visibility = Visibility.Collapsed;
                return;
            }

            // Check if window has enough vertical room to display the dimmed 1-line previous context anchor
            double origH = _config.ShowOriginal ? OriginalText.LineHeight + 6 : 0;
            double prevH = PrevTranslatedText.LineHeight + 4;
            double trans1H = TranslatedText.LineHeight + 4;
            double availH = Math.Max(trans1H, SubtitleArea.ActualHeight - 4);
            bool canShowPrevAnchor = (availH - origH) >= (prevH + trans1H);

            int idxBefore = Math.Clamp(_transSentences.Count - 1 - _transSentenceBack, 0, _transSentences.Count - 1);
            bool wantPrevAnchor = canShowPrevAnchor && idxBefore > 0 && (_transSentenceBack > 0 || _showPrevTransAnchor);

            int movieTransMaxLines = wantPrevAnchor
                ? Math.Clamp((int)Math.Floor((availH - origH - prevH) / Math.Max(16, TranslatedText.LineHeight)), 1, 2)
                : Math.Clamp(transMaxLines, 1, 2);

            bool pageFlipped = RenderMovieSentence(_transSentences, TranslatedText, availW, movieTransMaxLines, ref _transSentenceBack, slideByOneLine: true);
            if (pageFlipped)
                _showPrevTransAnchor = true;

            int idx = Math.Clamp(_transSentences.Count - 1 - _transSentenceBack, 0, _transSentences.Count - 1);
            if (canShowPrevAnchor && idx > 0 && (_transSentenceBack > 0 || _showPrevTransAnchor))
            {
                string prevSent = _transSentences[idx - 1].Trim();
                if (!string.IsNullOrEmpty(prevSent))
                {
                    var prevLines = WrapIntoWholeLines(prevSent, PrevTranslatedText, availW);
                    PrevTranslatedText.Text = prevLines.Count > 0 ? prevLines[^1] : "";
                    PrevTranslatedText.Visibility = string.IsNullOrEmpty(PrevTranslatedText.Text) ? Visibility.Collapsed : Visibility.Visible;
                }
                else
                {
                    PrevTranslatedText.Text = "";
                    PrevTranslatedText.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                PrevTranslatedText.Text = "";
                PrevTranslatedText.Visibility = Visibility.Collapsed;
            }

            if ((animateNewSentence || pageFlipped) && _transSentenceBack == 0)
                AnimateSentenceSwap(TranslatedText);
            return;
        }

        PrevTranslatedText.Text = "";
        PrevTranslatedText.Visibility = Visibility.Collapsed;

        string raw = _currentOutput.ToString().Trim();
        if (string.IsNullOrEmpty(raw))
        {
            _scrollLinesBack = 0;
            _maxScrollLinesBack = 0;
            return;
        }

        TranslatedText.Text = FormatWindowWholeLines(raw, TranslatedText, availW, transMaxLines, _scrollLinesBack, out int maxBack);
        _maxScrollLinesBack = maxBack;
        if (_scrollLinesBack > _maxScrollLinesBack)
            _scrollLinesBack = _maxScrollLinesBack;
    }

    private bool RenderMovieSentence(List<string> sentences, TextBlock tb, double availW, int maxLines, ref int sentenceBack, bool slideByOneLine = false)
    {
        bool pageFlipped = false;
        sentenceBack = Math.Clamp(sentenceBack, 0, Math.Max(0, sentences.Count - 1));
        int idx = sentences.Count - 1 - sentenceBack;
        string sentence = sentences[idx].Trim();
        if (string.IsNullOrEmpty(sentence))
        {
            tb.Text = "";
            return false;
        }

        var lines = WrapIntoWholeLines(sentence, tb, availW);

        // If a run-on live sentence exceeds movie subtitle height (e.g. >2 lines without punctuation),
        // slide smoothly: archive the oldest line into the dimmed upper context card while keeping
        // the continuing line(s) right below so the viewer never loses the subject or context!
        if (sentenceBack == 0 && lines.Count > maxLines)
        {
            int archiveCount = slideByOneLine ? 1 : maxLines;
            string archived = JoinLinesSmart(lines.GetRange(0, archiveCount));
            string remainder = JoinLinesSmart(lines.GetRange(archiveCount, lines.Count - archiveCount));
            if (!string.IsNullOrWhiteSpace(archived) && !string.IsNullOrWhiteSpace(remainder))
            {
                sentences[^1] = archived;
                sentences.Add(remainder);
                if (sentences.Count > 200)
                    sentences.RemoveAt(0);
                lines = WrapIntoWholeLines(remainder, tb, availW);
                pageFlipped = true;
            }
        }

        if (lines.Count > maxLines)
            lines = lines.GetRange(lines.Count - maxLines, maxLines);

        tb.Text = string.Join("\n", lines);
        return pageFlipped;
    }

    private static string JoinLinesSmart(List<string> lines)
    {
        var sb = new StringBuilder();
        foreach (string line in lines)
        {
            string t = line.Trim();
            if (t.Length == 0) continue;
            if (sb.Length > 0 && NeedsSpaceBetween(sb[^1], t[0]))
                sb.Append(' ');
            sb.Append(t);
        }
        return sb.ToString();
    }

    private List<string> WrapIntoWholeLines(string text, TextBlock tb, double maxWidth)
    {
        text = text.Replace("\r", " ").Replace("\n", " ");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch);
        double fontSize = tb.FontSize;

        double Measure(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, fontSize, Brushes.White, dpi);
            return ft.WidthIncludingTrailingWhitespace;
        }

        var lines = new List<string>();
        int start = 0;
        int len = text.Length;

        while (start < len)
        {
            while (start < len && text[start] == ' ') start++;
            if (start >= len) break;

            int lo = 1, hi = len - start, best = 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (Measure(text.Substring(start, mid)) <= maxWidth)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            int end = start + best;
            if (end < len && IsWordJoinChar(text[end - 1]) && IsWordJoinChar(text[end]))
            {
                int spaceIdx = text.LastIndexOf(' ', end - 1, best);
                if (spaceIdx > start)
                    end = spaceIdx;
            }

            lines.Add(text.Substring(start, end - start).TrimEnd());
            start = end;
        }

        return lines;
    }

    private string FormatWindowWholeLines(string text, TextBlock tb, double maxWidth, int maxLines, int scrollLinesBack, out int maxBack)
    {
        text = text.Replace("\r", " ").Replace("\n", " ");

        // Fast-path: when pinned to live bottom (scrollLinesBack == 0), only measure a bounded tail window
        // instead of re-measuring 6000 historical chars on every incoming delta.
        bool wasTailTruncated = false;
        int approxCharsPerLine = Math.Max(16, (int)(maxWidth / Math.Max(10, tb.FontSize * 0.5)));
        if (scrollLinesBack == 0)
        {
            int fastTailBudget = Math.Max(260, (maxLines + 4) * approxCharsPerLine);
            if (text.Length > fastTailBudget)
            {
                wasTailTruncated = true;
                text = text[^fastTailBudget..];
                int spaceCut = text.IndexOf(' ');
                if (spaceCut > 0 && spaceCut < 24)
                    text = text[(spaceCut + 1)..];
            }
        }

        var lines = WrapIntoWholeLines(text, tb, maxWidth);

        maxBack = Math.Max(wasTailTruncated ? 1 : 0, lines.Count - maxLines);
        if (lines.Count <= maxLines)
            return string.Join("\n", lines);

        int back = Math.Clamp(scrollLinesBack, 0, maxBack);
        int sliceStart = lines.Count - maxLines - back;
        return string.Join("\n", lines.GetRange(sliceStart, maxLines));
    }

    private static bool IsWordJoinChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
        c == '\'' || c == '-' || (c >= 0xAC00 && c <= 0xD7A3);

    private static SolidColorBrush ParseBrushOrDefault(string? hex, Color fallback)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                if (ColorConverter.ConvertFromString(hex.Trim()) is Color c)
                    return new SolidColorBrush(c);
            }
            catch { }
        }
        return new SolidColorBrush(fallback);
    }

    private void SetChromeVisible(bool visible)
    {
        if (_isHoverUiVisible == visible) return;
        _isHoverUiVisible = visible;

        ToolbarGrid.IsHitTestVisible = visible;
        var anim = new DoubleAnimation(visible ? 1.0 : 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        ToolbarGrid.BeginAnimation(OpacityProperty, anim);

        if (visible)
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(Math.Max(0.84, _config.BackgroundOpacity) * 255), 205, 248);
            RootBorder.Background = new SolidColorBrush(Color.FromArgb(alpha, 18, 18, 21));
            RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            byte idleAlpha = _config.BackgroundOpacity <= 0.04
                ? (byte)1
                : (byte)Math.Clamp((int)Math.Round(_config.BackgroundOpacity * 255), 1, 240);
            RootBorder.Background = new SolidColorBrush(Color.FromArgb(idleAlpha, 12, 12, 14));
            RootBorder.BorderBrush = Brushes.Transparent;
        }
    }

    private void RestoreWindowBounds()
    {
        Width = Math.Max(420, _config.WindowWidth);
        Height = Math.Max(96, _config.WindowHeight);

        double sw = SystemParameters.PrimaryScreenWidth;
        double sh = SystemParameters.PrimaryScreenHeight;

        if (_config.WindowLeft >= 0 && _config.WindowLeft < sw - 80 &&
            _config.WindowTop >= 0 && _config.WindowTop < sh - 60)
        {
            Left = _config.WindowLeft;
            Top = _config.WindowTop;
        }
        else
        {
            Left = (sw - Width) / 2;
            Top = sh - Height - 70;
        }
    }

    private void ApplyVisualConfig()
    {
        TranslatedText.FontSize = Math.Clamp(_config.FontSize, 14, 42);
        TranslatedText.LineHeight = Math.Ceiling(TranslatedText.FontSize * 1.48);
        var transBrush = ParseBrushOrDefault(_config.TranslatedColor, Colors.White);
        TranslatedText.Foreground = transBrush;
        PrevTranslatedText.FontSize = Math.Max(13, Math.Round(TranslatedText.FontSize * 0.76));
        PrevTranslatedText.LineHeight = Math.Ceiling(PrevTranslatedText.FontSize * 1.42);
        PrevTranslatedText.Foreground = transBrush;
        OriginalText.FontSize = Math.Max(13, Math.Round(TranslatedText.FontSize * 0.68));
        OriginalText.LineHeight = Math.Ceiling(OriginalText.FontSize * 1.45);
        OriginalText.Foreground = ParseBrushOrDefault(_config.OriginalColor, Color.FromRgb(0xF0, 0xF2, 0xF5));
        OriginalText.Visibility = _config.ShowOriginal ? Visibility.Visible : Visibility.Collapsed;
        BilingualBtn.Content = _config.ShowOriginal ? "双语" : "单语";
        StyleBtn.Content = IsMovieStyle ? "逐句" : "滚动";
        SubtitleStack.VerticalAlignment = IsMovieStyle ? VerticalAlignment.Center : VerticalAlignment.Top;
        ModeBtn.Content = _config.TranslateMode == "dual" ? "混说" : "同传";
        AudioSourceBtn.Content = FormatAudioSourceLabel(_config.AudioSource);
        LangBtn.Content = $"{_config.TargetLanguage} ▾";

        UpdateShieldButtonVisual();
        RefreshDisplayedSubtitles();

        bool prev = _isHoverUiVisible;
        _isHoverUiVisible = !prev;
        SetChromeVisible(prev);
    }

    private void ApplyCaptureProtection()
    {
        NativeMethods.ApplyCaptureExclusion(this, _config.ExcludeFromCapture);
        UpdateShieldButtonVisual();
    }

    private void UpdateShieldButtonVisual()
    {
        ShieldBtn.Content = _config.ExcludeFromCapture ? "隐身" : "可见";
        ShieldBtn.Foreground = _config.ExcludeFromCapture
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA));
    }

    private void SetStatus(string state, string message)
    {
        StatusText.Text = message;
        StatusDot.Fill = state switch
        {
            "connected" => new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF5)),
            "connecting" => new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xAA)),
            "error" => new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            _ => new SolidColorBrush(Color.FromRgb(0x71, 0x71, 0x7A))
        };
    }

    private async Task StartTranslationAsync()
    {
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            SetStatus("error", "未配置 API Key");
            return;
        }

        _isRunning = true;
        StartStopBtn.Content = "暂停";
        OriginalText.Text = "";
        PrevTranslatedText.Text = "";
        PrevTranslatedText.Visibility = Visibility.Collapsed;
        TranslatedText.Text = "";
        _currentInput.Clear();
        _currentOutput.Clear();
        _origSentences.Clear();
        _transSentences.Clear();
        _origSentenceClosed = true;
        _transSentenceClosed = true;
        _showPrevTransAnchor = false;
        _lastOrigDeltaAt = DateTime.MinValue;
        _lastTransDeltaAt = DateTime.MinValue;
        _origSentenceBack = 0;
        _transSentenceBack = 0;
        _origScrollLinesBack = 0;
        _maxOrigScrollLinesBack = 0;
        _scrollLinesBack = 0;
        _maxScrollLinesBack = 0;
        _turnEnded = true;
        WakeSubtitles(restartFade: false);

        _audio.Start(_config.AudioSource, _config.MicDeviceId);
        if (_config.TranslateMode == "dual")
            _textTranslator.Start(_config);
        else
            _textTranslator.Stop();
        await _gemini.StartAsync(_config);
    }

    private async Task StopTranslationAsync()
    {
        _isRunning = false;
        StartStopBtn.Content = "开始";

        _audio.Stop();
        _textTranslator.Stop();
        await _gemini.StopAsync();
    }

    private async void StartStopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
            await StopTranslationAsync();
        else
            await StartTranslationAsync();
    }

    private void LangBtn_Click(object sender, RoutedEventArgs e)
    {
        LangPopup.IsOpen = !LangPopup.IsOpen;
        if (LangPopup.IsOpen && _config.ExcludeFromCapture)
        {
            // Also exclude the popup window from screen capture
            Dispatcher.BeginInvoke(() =>
            {
                if (LangPopup.Child != null && PresentationSource.FromVisual(LangPopup.Child) is HwndSource src)
                    NativeMethods.SetWindowDisplayAffinity(src.Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            }, DispatcherPriority.Loaded);
        }
    }

    private async void LangOption_Click(object sender, RoutedEventArgs e)
    {
        LangPopup.IsOpen = false;
        if (sender is Button btn && btn.Tag is string lang && lang != _config.TargetLanguage)
        {
            _config.TargetLanguage = lang;
            _config.Save();
            LangBtn.Content = $"{lang} ▾";
            if (_isRunning)
                await StartTranslationAsync();
        }
    }

    private void LangPopup_Closed(object? sender, EventArgs e)
    {
        if (!IsMouseOver)
            _hideTimer.Start();
    }

    private async void ModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.TranslateMode = _config.TranslateMode == "dual" ? "live" : "dual";
        _config.Save();
        ModeBtn.Content = _config.TranslateMode == "dual" ? "混说" : "同传";
        if (_isRunning)
            await StartTranslationAsync();
    }

    private static string FormatAudioSourceLabel(string src) => src switch
    {
        "mic" => "麦克风",
        "both" => "系统+麦",
        _ => "系统"
    };

    private void AudioSourceBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.AudioSource = _config.AudioSource switch
        {
            "system" => "mic",
            "mic" => "both",
            _ => "system"
        };
        _config.Save();
        string label = FormatAudioSourceLabel(_config.AudioSource);
        AudioSourceBtn.Content = label;
        if (_isRunning)
        {
            _audio.Start(_config.AudioSource, _config.MicDeviceId);
            string modeLabel = _config.TranslateMode == "dual" ? "混说" : "同传";
            SetStatus("connected", $"{modeLabel} · {label} → {_config.TargetLanguage}");
        }
    }

    private void BilingualBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.ShowOriginal = !_config.ShowOriginal;
        _config.Save();
        OriginalText.Visibility = _config.ShowOriginal ? Visibility.Visible : Visibility.Collapsed;
        BilingualBtn.Content = _config.ShowOriginal ? "双语" : "单语";
        RefreshDisplayedSubtitles();
    }

    private void StyleBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.SubtitleStyle = IsMovieStyle ? "scroll" : "movie";
        _config.Save();
        StyleBtn.Content = IsMovieStyle ? "逐句" : "滚动";
        SubtitleStack.VerticalAlignment = IsMovieStyle ? VerticalAlignment.Center : VerticalAlignment.Top;
        _origSentenceBack = 0;
        _transSentenceBack = 0;
        _origScrollLinesBack = 0;
        _scrollLinesBack = 0;
        WakeSubtitles(restartFade: IsMovieStyle);
        RefreshDisplayedSubtitles();
    }

    private void ShieldBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.ExcludeFromCapture = !_config.ExcludeFromCapture;
        _config.Save();
        ApplyCaptureProtection();
    }

    private async void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        string previousKey = _config.ApiKey;
        var win = new SettingsWindow(_config) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _config.Save();
            ApplyVisualConfig();
            ApplyCaptureProtection();
            if (_isRunning || (!string.IsNullOrWhiteSpace(_config.ApiKey) && _config.ApiKey != previousKey))
            {
                await StartTranslationAsync();
                if (!IsMouseOver && !LangPopup.IsOpen)
                    _hideTimer.Start();
            }
        }
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void RootBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        _hideTimer.Stop();
        WakeSubtitles(restartFade: false);
        SetChromeVisible(true);
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!LangPopup.IsOpen)
            _hideTimer.Start();
        if (IsMovieStyle && _isRunning && _origSentenceBack == 0 && _transSentenceBack == 0)
            _subtitleFadeTimer.Start();
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        string modeLabel = _config.TranslateMode == "dual" ? "混说" : "同传";
        WakeSubtitles(restartFade: false);

        if (IsMovieStyle)
        {
            if (_config.ShowOriginal && OriginalText.IsMouseOver)
            {
                if (_origSentences.Count <= 1 && _origSentenceBack <= 0) return;

                if (e.Delta > 0)
                    _origSentenceBack = Math.Min(_origSentences.Count - 1, _origSentenceBack + 1);
                else if (e.Delta < 0)
                    _origSentenceBack = Math.Max(0, _origSentenceBack - 1);

                RenderOriginalSubtitle(animateNewSentence: false);

                if (_origSentenceBack > 0)
                    StatusText.Text = $"回看原文 (前 {_origSentenceBack} 句) · 向下滚回实时";
                else if (_transSentenceBack > 0)
                    StatusText.Text = $"回看译文 (前 {_transSentenceBack} 句) · 向下滚回实时";
                else if (_isRunning)
                    StatusText.Text = $"{modeLabel} · {_config.TargetLanguage}";

                e.Handled = true;
                return;
            }

            if (_transSentences.Count <= 1 && _transSentenceBack <= 0) return;

            if (e.Delta > 0)
                _transSentenceBack = Math.Min(_transSentences.Count - 1, _transSentenceBack + 1);
            else if (e.Delta < 0)
                _transSentenceBack = Math.Max(0, _transSentenceBack - 1);

            RenderTranslatedSubtitle(animateNewSentence: false);

            if (_transSentenceBack > 0)
                StatusText.Text = $"回看译文 (前 {_transSentenceBack} 句) · 向下滚回实时";
            else if (_origSentenceBack > 0)
                StatusText.Text = $"回看原文 (前 {_origSentenceBack} 句) · 向下滚回实时";
            else if (_isRunning)
                StatusText.Text = $"{modeLabel} · {_config.TargetLanguage}";

            e.Handled = true;
            return;
        }

        if (_config.ShowOriginal && OriginalText.IsMouseOver)
        {
            if (_maxOrigScrollLinesBack <= 0 && _origScrollLinesBack <= 0) return;

            if (e.Delta > 0)
                _origScrollLinesBack++;
            else if (e.Delta < 0)
                _origScrollLinesBack = Math.Max(0, _origScrollLinesBack - 1);

            RenderOriginalSubtitle();

            if (_origScrollLinesBack > 0)
                StatusText.Text = $"回看原文 (-{_origScrollLinesBack}行) · 向下滚回实时";
            else if (_scrollLinesBack > 0)
                StatusText.Text = $"回看译文 (-{_scrollLinesBack}行) · 向下滚回实时";
            else if (_isRunning)
                StatusText.Text = $"{modeLabel} · {_config.TargetLanguage}";

            e.Handled = true;
            return;
        }

        if (_maxScrollLinesBack <= 0 && _scrollLinesBack <= 0) return;

        if (e.Delta > 0)
            _scrollLinesBack++;
        else if (e.Delta < 0)
            _scrollLinesBack = Math.Max(0, _scrollLinesBack - 1);

        RenderTranslatedSubtitle();

        if (_scrollLinesBack > 0)
            StatusText.Text = $"回看译文 (-{_scrollLinesBack}行) · 向下滚回实时";
        else if (_origScrollLinesBack > 0)
            StatusText.Text = $"回看原文 (-{_origScrollLinesBack}行) · 向下滚回实时";
        else if (_isRunning)
            StatusText.Text = $"{modeLabel} · {_config.TargetLanguage}";

        e.Handled = true;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _config.WindowLeft = Left;
        _config.WindowTop = Top;
        _config.WindowWidth = Width;
        _config.WindowHeight = Height;
        _config.Save();

        _audio.Dispose();
        _textTranslator.Dispose();
        _gemini.Dispose();
    }
}
