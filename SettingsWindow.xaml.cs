using System.Windows;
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
        ModelBox.Text = _config.Model;
        FontSizeSlider.Value = Math.Clamp(_config.FontSize, 14, 38);
        OpacitySlider.Value = Math.Clamp(_config.BackgroundOpacity, 0.0, 0.9);
        ExcludeCaptureBox.IsChecked = _config.ExcludeFromCapture;
        UpdateLabels();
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

    private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _config.ApiKey = ApiKeyBox.Password.Trim();
        _config.ProxyUrl = ProxyBox.Text.Trim();
        _config.Model = string.IsNullOrWhiteSpace(ModelBox.Text) ? "gemini-4-live-translate" : ModelBox.Text.Trim();
        _config.FontSize = FontSizeSlider.Value;
        _config.BackgroundOpacity = OpacitySlider.Value;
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
