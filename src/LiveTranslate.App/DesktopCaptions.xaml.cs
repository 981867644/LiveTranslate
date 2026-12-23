using System.Windows;
using System.Windows.Input;
using LiveTranslate.Core;
using LiveTranslate.Core.Captions;

namespace LiveTranslate.App;

public partial class DesktopCaptions : Window
{
    private readonly AppSettings _settings;
    private CaptionSnapshot? _snapshot;
    private double _bottom;

    public DesktopCaptions(AppSettings settings)
    {
        _settings = settings;
        var area = SystemParameters.WorkArea;
        _bottom = area.Bottom - 48;
        InitializeComponent();
        Width = Math.Min(1080, area.Width * .86);
        Left = area.Left + (area.Width - Width) / 2;
        if (settings.DesktopLeft is double x && settings.DesktopBottom is double y
            && WindowPlacement.Visible(x, y - 90, Width))
        {
            Left = x;
            _bottom = y;
        }
        Top = _bottom - 90;
        UpdateTransparency();
        UpdateColors();
        UpdateScale();
    }

    internal static System.Windows.Media.SolidColorBrush CaptionBrush(int rgb) =>
        new(System.Windows.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    public void UpdateColors()
    {
        SourceLine.Foreground = CaptionBrush(_settings.DesktopSourceRgb);
        TargetLine.Foreground = CaptionBrush(_settings.DesktopTranslationRgb);
    }

    public void UpdateTransparency()
    {
        var opacity = 1 - _settings.DesktopBackgroundTransparency / 100.0;
        Panel.Background = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x13, 0x19, 0x24)) { Opacity = opacity };
        Panel.BorderBrush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x40, 0xB9, 0xD2, 0xEE)) { Opacity = opacity };
    }

    public void UpdateScale()
    {
        var scale = _settings.CaptionFontScale;
        SourceLine.FontSize = 17 * scale;
        TargetLine.FontSize = 24 * scale;
        SourceLine.LineHeight = Math.Ceiling(26 * scale);
        TargetLine.LineHeight = Math.Ceiling(35 * scale);
        Original.MaxHeight = SourceLine.LineHeight * 2;
        Translated.MaxHeight = TargetLine.LineHeight * 2;
        Original.ScrollToBottom();
        Translated.ScrollToBottom();
    }

    public void RenderSnapshot(CaptionSnapshot snapshot)
    {
        _snapshot = snapshot;
        var hide = _settings.HideDesktopSource;
        SourceButton.Content = hide ? "显示原文" : "隐藏原文";
        // In translation-only mode keep the last translation until the next one starts.
        var line = snapshot.Entries.LastOrDefault(l => (!hide && !l.IsSourceEmpty)
            || l.TranslationText.Length + l.TranslationPending.Length > 0);
        SourceLine.Text = hide ? "" : line?.FullSource ?? "";
        Original.Visibility = SourceLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        TargetLine.Text = line == null ? "等待字幕…" : line.TranslationText + line.TranslationPending;
        if (TargetLine.Text.Length == 0) TargetLine.Text = "…";
        Original.ScrollToBottom();
        Translated.ScrollToBottom();
    }

    private void ToggleSource(object sender, RoutedEventArgs e)
    {
        _settings.HideDesktopSource = !_settings.HideDesktopSource;
        if (_snapshot != null) RenderSnapshot(_snapshot);
        SettingsStore.Save(_settings);
    }

    private void Panel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        _bottom = Top + ActualHeight;
        _settings.DesktopLeft = Left;
        _settings.DesktopBottom = _bottom;
        SettingsStore.Save(_settings);
    }

    private void Bar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Top = _bottom - e.NewSize.Height;
    }

    private void CloseBar(object sender, RoutedEventArgs e) => Close();
}
