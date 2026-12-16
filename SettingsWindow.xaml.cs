using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GeminiLiveSubtitles.Models;
using GeminiLiveSubtitles.Services;
using GeminiLiveSubtitles.Utils;

namespace GeminiLiveSubtitles;

public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;
    private readonly List<MicDeviceItem> _mics;
    private string _selectedMicId;
    private AudioCaptureService? _micPreview;

    public SettingsWindow(AppConfig config)
    {
        InitializeComponent();
        _config = config;
        _selectedMicId = _config.MicDeviceId ?? "";
        _mics = AudioCaptureService.GetActiveMicrophones();

        SourceInitialized += (_, _) => NativeMethods.ApplyCaptureExclusion(this, _config.ExcludeFromCapture);

        ApiKeyBox.Password = _config.ApiKey;
        ApiBaseUrlBox.Text = _config.ApiBaseUrl ?? "";
        ProxyBox.Text = _config.ProxyUrl;
        TextModelBox.Text = string.IsNullOrWhiteSpace(_config.TextTranslateModel) ? "gemini-3.5-flash-lite" : _config.TextTranslateModel;
        ModelBox.Text = _config.Model;
        FontSizeSlider.Value = Math.Clamp(_config.FontSize, 14, 38);
        OpacitySlider.Value = Math.Clamp(_config.BackgroundOpacity, 0.0, 0.9);
        TransColorBox.Text = string.IsNullOrWhiteSpace(_config.TranslatedColor) ? "#FFFFFF" : _config.TranslatedColor;
        OrigColorBox.Text = string.IsNullOrWhiteSpace(_config.OriginalColor) ? "#F0F2F5" : _config.OriginalColor;
        ExcludeCaptureBox.IsChecked = _config.ExcludeFromCapture;

        PopulateMicMenu();
        UpdateLabels();
        UpdateColorPreviews();
        StartMicPreview();
    }

    private void PopulateMicMenu()
    {
        MicListPanel.Children.Clear();
        var itemStyle = Application.Current.FindResource("LangMenuItemBtn") as Style;

        var selected = _mics.FirstOrDefault(m => m.Id == _selectedMicId) ?? _mics[0];
        _selectedMicId = selected.Id;
        MicSelectText.Text = selected.Name;

        foreach (var mic in _mics)
        {
            var btn = new Button
            {
                Content = mic.Name,
                Tag = mic,
                Style = itemStyle
            };
            btn.Click += (_, _) =>
            {
                _selectedMicId = mic.Id;
                MicSelectText.Text = mic.Name;
                MicPopup.IsOpen = false;
                StartMicPreview();
            };
            MicListPanel.Children.Add(btn);
        }
    }

    private void StartMicPreview()
    {
        StopMicPreview();
        _micPreview = new AudioCaptureService();
        _micPreview.AudioLevelChanged += rms =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                double maxW = MicMeterTrack.ActualWidth > 0 ? MicMeterTrack.ActualWidth : 280;
                double pct = Math.Min(1.0, rms * 16.0);
                MicMeterFill.Width = pct * maxW;
            });
        };
        _micPreview.Start("mic", _selectedMicId);
    }

    private void StopMicPreview()
    {
        try { _micPreview?.Dispose(); } catch { }
        _micPreview = null;
        if (MicMeterFill != null) MicMeterFill.Width = 0;
    }

    private void MicSelectBtn_Click(object sender, RoutedEventArgs e)
    {
        MicPopup.IsOpen = !MicPopup.IsOpen;
        if (MicPopup.IsOpen && _config.ExcludeFromCapture)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (MicPopup.Child != null && PresentationSource.FromVisual(MicPopup.Child) is HwndSource src)
                    NativeMethods.SetWindowDisplayAffinity(src.Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            }, DispatcherPriority.Loaded);
        }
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
        _config.ApiBaseUrl = ApiBaseUrlBox.Text.Trim().TrimEnd('/');
        _config.ProxyUrl = ProxyBox.Text.Trim();
        _config.TextTranslateModel = string.IsNullOrWhiteSpace(TextModelBox.Text) ? "gemini-3.5-flash-lite" : TextModelBox.Text.Trim();
        _config.Model = string.IsNullOrWhiteSpace(ModelBox.Text) ? "gemini-4-live-translate" : ModelBox.Text.Trim();
        _config.MicDeviceId = _selectedMicId;
        _config.FontSize = FontSizeSlider.Value;
        _config.BackgroundOpacity = OpacitySlider.Value;
        _config.TranslatedColor = TryParseColor(TransColorBox.Text, out _) ? TransColorBox.Text.Trim() : "#FFFFFF";
        _config.OriginalColor = TryParseColor(OrigColorBox.Text, out _) ? OrigColorBox.Text.Trim() : "#F0F2F5";
        _config.ExcludeFromCapture = ExcludeCaptureBox.IsChecked == true;

        StopMicPreview();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        StopMicPreview();
        DialogResult = false;
        Close();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StopMicPreview();
    }
}
