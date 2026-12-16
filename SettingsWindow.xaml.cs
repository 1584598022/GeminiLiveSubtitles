using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GeminiLiveSubtitles.Models;
using GeminiLiveSubtitles.Utils;

namespace GeminiLiveSubtitles;

public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;

    public SettingsWindow(AppConfig config)
    {
        InitializeComponent();
        _config = config;

        SourceInitialized += (_, _) => NativeMethods.ApplyCaptureExclusion(this, _config.ExcludeFromCapture);

        ApiKeyBox.Password = _config.ApiKey;
        ProxyBox.Text = _config.ProxyUrl;
        TextModelBox.Text = string.IsNullOrWhiteSpace(_config.TextTranslateModel) ? "gemini-2.5-flash-lite" : _config.TextTranslateModel;
        ModelBox.Text = _config.Model;
        FontSizeSlider.Value = Math.Clamp(_config.FontSize, 14, 38);
        OpacitySlider.Value = Math.Clamp(_config.BackgroundOpacity, 0.0, 0.9);
        TransColorBox.Text = string.IsNullOrWhiteSpace(_config.TranslatedColor) ? "#FFFFFF" : _config.TranslatedColor;
        OrigColorBox.Text = string.IsNullOrWhiteSpace(_config.OriginalColor) ? "#F0F2F5" : _config.OriginalColor;
        ExcludeCaptureBox.IsChecked = _config.ExcludeFromCapture;
        UpdateLabels();
        UpdateColorPreviews();
    }

    private void UpdateLabels()
    {
        if (FontSizeLabel != null)
            FontSizeLabel.Text = $"字号: {(int)FontSizeSlider.Value}";
        if (OpacityLabel != null)
        {
            int pct = (int)Math.Round(OpacitySlider.Value * 100);
            OpacityLabel.Text = pct == 0 ? "字幕底色: 纯透明" : $"字幕底色: {pct}%";
        }
    }

    private void UpdateColorPreviews()
    {
        if (TransColorPreview != null && TryParseColor(TransColorBox.Text, out var tc))
            TransColorPreview.Background = new SolidColorBrush(tc);
        if (OrigColorPreview != null && TryParseColor(OrigColorBox.Text, out var oc))
            OrigColorPreview.Background = new SolidColorBrush(oc);
    }

    private static bool TryParseColor(string? hex, out Color color)
    {
        color = Colors.White;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color c)
            {
                color = c;
                return true;
            }
        }
        catch { }
        return false;
    }

    private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void TransColorPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
            TransColorBox.Text = hex;
    }

    private void OrigColorPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
            OrigColorBox.Text = hex;
    }

    private void TransColorBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateColorPreviews();

    private void OrigColorBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateColorPreviews();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _config.ApiKey = ApiKeyBox.Password.Trim();
        _config.ProxyUrl = ProxyBox.Text.Trim();
        _config.TextTranslateModel = string.IsNullOrWhiteSpace(TextModelBox.Text) ? "gemini-2.5-flash-lite" : TextModelBox.Text.Trim();
        _config.Model = string.IsNullOrWhiteSpace(ModelBox.Text) ? "gemini-4-live-translate" : ModelBox.Text.Trim();
        _config.FontSize = FontSizeSlider.Value;
        _config.BackgroundOpacity = OpacitySlider.Value;
        _config.TranslatedColor = TryParseColor(TransColorBox.Text, out _) ? TransColorBox.Text.Trim() : "#FFFFFF";
        _config.OriginalColor = TryParseColor(OrigColorBox.Text, out _) ? OrigColorBox.Text.Trim() : "#F0F2F5";
        _config.ExcludeFromCapture = ExcludeCaptureBox.IsChecked == true;

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
