using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LiveTranslate.Core;
using LiveTranslate.Core.Captions;

namespace LiveTranslate.App;

public partial class DesktopCaptions : Window
{
    private const int VisibleLines = 2;
    private const int PreviousSentenceMs = 3000;
    private readonly DispatcherTimer _expiry = new();
    private readonly AppSettings _settings;
    private CaptionSnapshot? _snapshot;
    private double _bottom;

    public DesktopCaptions(AppSettings settings)
    {
        _settings = settings;
        var area = SystemParameters.WorkArea;
        _bottom = area.Bottom - 48;
        InitializeComponent();
        _expiry.Tick += (_, _) =>
        {
            if (_snapshot != null) RenderSnapshot(_snapshot);
        };
        Closed += (_, _) => _expiry.Stop();
        Width = Math.Min(1080, area.Width * .86);
        Left = area.Left + (area.Width - Width) / 2;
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
        Original.MaxHeight = SourceLine.LineHeight * VisibleLines;
        Translated.MaxHeight = TargetLine.LineHeight * VisibleLines;
        Original.ScrollToBottom();
        Translated.ScrollToBottom();
    }

    public void RenderSnapshot(CaptionSnapshot snapshot)
    {
        _snapshot = snapshot;
        _expiry.Stop();
        var now = Environment.TickCount64;
        long? remaining = null;
        var hide = _settings.HideDesktopSource;
        SourceButton.Content = hide ? "显示原文" : "隐藏原文";
        // 原文与译文可能交错到达，各自等有新内容时再滚动。
        SourceLine.Text = hide ? "" : RecentText(snapshot, line => (line.FullSource, line.SourceFinalTick), now, ref remaining);
        Original.Visibility = SourceLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var translation = RecentText(snapshot,
            line => (line.TranslationText + line.TranslationPending, line.TranslationFinalTick), now, ref remaining);
        if (translation.Length == 0)
            translation = SourceLine.Text.Length > 0 ? "…" : "等待字幕…";
        TargetLine.Text = translation;
        if (remaining is > 0)
        {
            _expiry.Interval = TimeSpan.FromMilliseconds(remaining.Value);
            _expiry.Start();
        }
        Original.ScrollToBottom();
        Translated.ScrollToBottom();
    }

    private static string RecentText(CaptionSnapshot snapshot, Func<CaptionLine, (string, long?)> select,
        long now, ref long? remaining)
    {
        // 每段至少占一行，长句由 TextBlock 自动折行，滚到底部后只露出最后两行。
        var lines = new List<string>(VisibleLines);
        for (var i = snapshot.Entries.Count - 1; i >= 0 && lines.Count < VisibleLines; i--)
        {
            var entry = snapshot.Entries[i];
            if (entry.Sequence < snapshot.SessionStartSequence) break;
            var (text, finalTick) = select(entry);
            if (string.IsNullOrWhiteSpace(text)) continue;
            // 最新一句始终保留。只有已有新句时，才检查旧句定稿后的剩余时间。
            if (lines.Count > 0 && finalTick is long started)
            {
                var left = started + PreviousSentenceMs - now;
                if (left <= 0) break;
                remaining = Math.Min(remaining ?? left, left);
            }
            lines.Add(text.Trim());
        }
        lines.Reverse();
        return string.Join("\n", lines);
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
    }

    private void Bar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Top = _bottom - e.NewSize.Height;
    }

    private void CloseBar(object sender, RoutedEventArgs e) => Close();
}
