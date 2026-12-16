using System.IO;
using System.Text.Json;

namespace GeminiLiveSubtitles.Models;

public class AppConfig
{
    public string ApiKey { get; set; } = "";
    public string ApiBaseUrl { get; set; } = ""; // empty = official https://generativelanguage.googleapis.com
    public string ProxyUrl { get; set; } = "http://127.0.0.1:10808";
    public string TranslateMode { get; set; } = "live"; // "live" (极速同传，默认) or "dual" (精准混说)
    public string TranscribeModel { get; set; } = "gemini-transcribe-live-1";
    public string TextTranslateModel { get; set; } = "gemini-3.5-flash-lite";
    public string Model { get; set; } = "gemini-4-live-translate";
    public string TargetLanguage { get; set; } = "简体中文";
    public string AudioSource { get; set; } = "system"; // "system", "mic", or "both"
    public string MicDeviceId { get; set; } = ""; // empty = system default mic
    public bool ShowOriginal { get; set; } = true;
    public string SubtitleStyle { get; set; } = "movie"; // "movie" (电影逐句，默认) or "scroll" (连续滚动)
    public bool ExcludeFromCapture { get; set; } = true;
    public double FontSize { get; set; } = 22;
    public string TranslatedColor { get; set; } = "#FFFFFF";
    public string OriginalColor { get; set; } = "#F0F2F5";
    public double BackgroundOpacity { get; set; } = 0.0;
    public double WindowLeft { get; set; } = -1;
    public double WindowTop { get; set; } = -1;
    public double WindowWidth { get; set; } = 820;
    public double WindowHeight { get; set; } = 165;

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null) return cfg;
            }
        }
        catch { }

        return new AppConfig();
    }

    public void Save()
    {
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, opts));
        }
        catch { }
    }
}
