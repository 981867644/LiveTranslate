using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using LiveTranslate.Core;
using LiveTranslate.Core.Audio;
using LiveTranslate.Core.Captions;
using LiveTranslate.Core.Protocol;
using LiveTranslate.Core.Realtime;

namespace LiveTranslate.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly LanguagePicker _languages;
    private readonly CaptionStore _captions;
    private readonly TranslationSession _session;
    private bool _showUsageOnStop;
    private readonly ObservableCollection<CaptionItemViewModel> _items = new();
    private readonly Dictionary<long, CaptionItemViewModel> _itemsById = new();
    private readonly DispatcherTimer _timer;
    private readonly SolidColorBrush _okBrush = new((Color)ColorConverter.ConvertFromString("#FF35C58A"));
    private readonly SolidColorBrush _warnBrush = new((Color)ColorConverter.ConvertFromString("#FFF2B24C"));
    private readonly SolidColorBrush _errorBrush = new((Color)ColorConverter.ConvertFromString("#FFF06262"));
    private readonly SolidColorBrush _idleBrush = new((Color)ColorConverter.ConvertFromString("#FF66748A"));
    private readonly System.Windows.Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _placementTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _exiting;
    private bool _loadingDevices;
    private bool _resettingStyle;
    private DesktopCaptions? _desktop;
    private SessionPhase _phase = SessionPhase.Idle;
    private int _lastAudioSeconds = -1;

    public MainWindow()
    {
        InitializeComponent();
        _languages = new(SourceLanguageCombo, TargetLanguageCombo);

        _settings = SettingsStore.Load();
        SettingsStore.SaveFailed += ReportSaveFailure;
        AutoFollowCheck.IsChecked = _settings.AutoFollow;
        AutoFollowCheck.Click += (_, _) =>
        {
            _settings.AutoFollow = AutoFollowCheck.IsChecked == true;
            SettingsStore.Save(_settings);
        };
        UpdateCaptionColors();
        ConfigureSlider(TransparencySlider, _settings.DesktopBackgroundTransparency, value =>
        {
            _settings.DesktopBackgroundTransparency = (int)value;
            _desktop?.UpdateTransparency();
        });
        ConfigureSlider(FontScaleSlider, _settings.CaptionFontScale * 100, value =>
        {
            _settings.CaptionFontScale = value / 100;
            UpdateFontScale();
        });
        _captions = new CaptionStore();
        _session = new TranslationSession(_settings, _captions, options => new TrtcClient(options, Dispatcher));
        SetSource(_settings.UseMicrophone ? AudioSourceKind.Microphone : AudioSourceKind.SystemLoopback);

        CaptionList.DataContext = _items;
        CaptionList.ItemsSource = _items;

        _languages.Load(_settings);
        _languages.Changed += () =>
        {
            _languages.Read(_settings);
            SettingsStore.Save(_settings);
        };
        DeviceCombo.SelectionChanged += (_, _) =>
        {
            if (_loadingDevices || DeviceCombo.SelectedItem is not AudioDeviceInfo info) return;
            SetSource(info.Kind);
            RememberSelectedDevice();
            SettingsStore.Save(_settings);
        };
        LoadDevices(PreferredDevice);
        if (_settings.DesktopVisible) Loaded += (_, _) => OpenDesktop();
        ApplySettingsToUi();
        _placementTimer.Tick += (_, _) => SavePlacement();
        LocationChanged += (_, _) => SchedulePlacementSave();
        SizeChanged += (_, _) => SchedulePlacementSave();
        StateChanged += (_, _) => SchedulePlacementSave();

        _session.StatusChanged += OnSessionStatus;
        _session.Notice += text => ShowBanner(text, isError: false);
        _captions.Changed += OnCaptionsChanged;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += OnTimerTick;
        _timer.Start();

        UpdateStartButton();
        ShowModelChip();
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => RestoreWindow());
        menu.Items.Add("退出", null, (_, _) => ExitFromTray());
        using var stream = Application.GetResourceStream(new Uri("app.ico", UriKind.Relative)).Stream;
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, 16, 16),
            Text = "实时翻译字幕",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => RestoreWindow();
        SourceInitialized += (_, _) => WindowTheme.EnableDarkTitleBar(this);
    }

    // ------------------------------------------------------------------ 初始化


    private void ReportSaveFailure() =>
        ShowBanner("设置未能写入磁盘，请检查配置目录权限和可用空间。", isError: true);

    private string? PreferredDevice => _settings.UseMicrophone
        ? _settings.MicrophoneDeviceId : _settings.LoopbackDeviceId;

    private void SetSource(AudioSourceKind kind)
    {
        _session.SelectedSourceKind = kind;
        _settings.UseMicrophone = kind == AudioSourceKind.Microphone;
        SystemSourceButton.IsChecked = !_settings.UseMicrophone;
        MicSourceButton.IsChecked = _settings.UseMicrophone;
    }

    private void LoadDevices(string? preferredId)
    {
        _loadingDevices = true;
        try { PopulateDevices(preferredId); }
        finally { _loadingDevices = false; }
    }

    private void PopulateDevices(string? preferredId)
    {
        var devices = AudioDevices.Enumerate();
        DeviceCombo.ItemsSource = devices;

        if (devices.Count == 0)
        {
            ShowBanner("未检测到可用的音频设备。请检查声卡、扬声器或麦克风是否已连接。", isError: true);
            DeviceCombo.SelectedItem = null;
            return;
        }

        var selected = devices.FirstOrDefault(d => d.Kind == _session.SelectedSourceKind && d.PersistentId == preferredId)
                       ?? devices.FirstOrDefault(d => d.IsDefault && d.Kind == _session.SelectedSourceKind)
                       ?? devices.FirstOrDefault(d => d.Kind == _session.SelectedSourceKind);
        DeviceCombo.SelectedItem = selected;
        if (selected == null)
            ShowBanner("当前输入源没有可用设备，请切换输入源或刷新设备。", isError: true);
        else if (string.IsNullOrEmpty(preferredId))
            RememberSelectedDevice();
    }

    private void ConfigureSlider(System.Windows.Controls.Slider slider, double initial, Action<double> update)
    {
        slider.Value = Math.Round(initial);
        slider.ValueChanged += (_, e) =>
        {
            update(e.NewValue);
            if (!_resettingStyle && !slider.IsMouseCaptureWithin) SettingsStore.Save(_settings);
        };
        slider.IsMouseCaptureWithinChanged += (_, _) =>
        {
            if (!_resettingStyle && !slider.IsMouseCaptureWithin) SettingsStore.Save(_settings);
        };
    }

    private void ApplyTopmost()
    {
        Topmost = _settings.AlwaysOnTop;
        TopMostButton.IsChecked = Topmost;
        TopMostButton.Content = Topmost ? "已置顶" : "置顶";
        TopMostButton.ToolTip = Topmost ? "取消主窗口置顶" : "主窗口置顶";
    }

    private void ApplySettingsToUi()
    {
        ApplyTopmost();
        UpdateFontScale();
        if (_settings.WindowLeft is { } left && _settings.WindowTop is { } top
            && WindowPlacement.Visible(left, top, _settings.WindowWidth))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        Width = _settings.WindowWidth;
        Height = _settings.WindowHeight;
        if (_settings.MainMaximized) WindowState = WindowState.Maximized;
    }

    private void UpdateFontScale()
    {
        _desktop?.UpdateScale();
        Resources["SourceFontSize"] = 12.0 * _settings.CaptionFontScale;
        Resources["TranslationFontSize"] = 16.0 * _settings.CaptionFontScale;
    }


    private void ShowModelChip()
    {
        ModelChip.Text = _settings.UseDoubao ? "豆包同传 2.0" : _settings.UseTrtc ? "腾讯 TRTC 2.0" : _settings.UseTencent ? "腾讯 TRTC" : _settings.BailianModel;
        ModelChip.ToolTip = ModelChip.Text;
    }

    // ------------------------------------------------------------------ 界面交互

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private sealed class DialogOwner(Window window) : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle => new System.Windows.Interop.WindowInteropHelper(window).Handle;
    }

    private void ChooseCaptionColor(object sender, RoutedEventArgs e)
    {
        bool source = sender == SourceColorButton;
        int rgb = source ? _settings.DesktopSourceRgb : _settings.DesktopTranslationRgb;
        using var picker = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.Color.FromArgb(rgb | unchecked((int)0xFF000000))
        };
        if (picker.ShowDialog(new DialogOwner(this)) != System.Windows.Forms.DialogResult.OK) return;
        int selected = picker.Color.ToArgb() & 0xFFFFFF;
        if (source) _settings.DesktopSourceRgb = selected;
        else _settings.DesktopTranslationRgb = selected;
        UpdateCaptionColors();
        SettingsStore.Save(_settings);
    }

    private void ResetCaptionStyle(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        _resettingStyle = true;
        try
        {
            TransparencySlider.Value = defaults.DesktopBackgroundTransparency;
            FontScaleSlider.Value = defaults.CaptionFontScale * 100;
        }
        finally { _resettingStyle = false; }
        _settings.DesktopSourceRgb = AppSettings.DefaultSourceRgb;
        _settings.DesktopTranslationRgb = AppSettings.DefaultTranslationRgb;
        UpdateCaptionColors();
        SettingsStore.Save(_settings);
    }

    private void UpdateCaptionColors()
    {
        SourceSwatch.Background = DesktopCaptions.CaptionBrush(_settings.DesktopSourceRgb);
        TranslationSwatch.Background = DesktopCaptions.CaptionBrush(_settings.DesktopTranslationRgb);
        _desktop?.UpdateColors();
    }

    private void DesktopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_desktop != null)
        {
            _desktop.Close();
            return;
        }

        OpenDesktop();
        _settings.DesktopVisible = true;
        SettingsStore.Save(_settings);
    }

    private void OpenDesktop()
    {
        // Keep this window independent so minimizing the main window leaves subtitles visible.
        _desktop = new DesktopCaptions(_settings);
        _desktop.Closed += (_, _) =>
        {
            _desktop = null;
            if (!_exiting)
            {
                _settings.DesktopVisible = false;
                SettingsStore.Save(_settings);
            }
            DesktopButton.ClearValue(ForegroundProperty);
        };
        _desktop.RenderSnapshot(_captions.GetSnapshot());
        _desktop.Show();
        DesktopButton.Foreground = (Brush)FindResource("AccentBrush");
    }

    protected override void OnClosed(EventArgs e)
    {
        SettingsStore.SaveFailed -= ReportSaveFailure;
        _timer.Stop();
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Icon?.Dispose();
        _tray.Dispose();
        _desktop?.Close();
        base.OnClosed(e);
    }

    private void TopMostButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AlwaysOnTop = TopMostButton.IsChecked == true;
        ApplyTopmost();
        SettingsStore.Save(_settings);
    }

    private void SourceButton_Click(object sender, RoutedEventArgs e)
    {
        var kind = ReferenceEquals(sender, SystemSourceButton) ? AudioSourceKind.SystemLoopback : AudioSourceKind.Microphone;
        var changed = _session.SelectedSourceKind != kind;
        SetSource(kind);
        if (!changed) return;
        LoadDevices(PreferredDevice);
        SettingsStore.Save(_settings);
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        LoadDevices(PreferredDevice);
    }

    private void RememberSelectedDevice()
    {
        if (DeviceCombo.SelectedItem is not AudioDeviceInfo info)
        {
            return;
        }

        if (info.Kind == AudioSourceKind.SystemLoopback)
        {
            _settings.LoopbackDeviceId = info.PersistentId;
        }
        else
        {
            _settings.MicrophoneDeviceId = info.PersistentId;
        }
    }

    private async void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_phase == SessionPhase.Idle)
        {
            if (!_settings.UseDoubao && !_settings.UseTencent && !_settings.UseTrtc && (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.BailianModel)))
            {
                ShowBanner("请先填写阿里云百炼 API Key 和模型名称。", isError: true);
                OpenSettings();
                return;
            }

            if (DeviceCombo.SelectedItem is not AudioDeviceInfo)
            {
                ShowBanner("请先选择一个音频输入源。", isError: true);
                return;
            }

            RememberSelectedDevice();
            _languages.Read(_settings);
            SettingsStore.Save(_settings);

            HideBanner();
            _captions.FinalizeLive();
            _session.Start();
        }
        else
        {
            _showUsageOnStop = true;
            _session.Stop();
            await _session.WaitForIdleAsync(9000);
        }

        UpdateStartButton();
    }

    private void UpdateStartButton()
    {
        _languages.SetEnabled(_phase == SessionPhase.Idle);
        StartStopButton.IsEnabled = _phase is SessionPhase.Idle or SessionPhase.Running or SessionPhase.Connecting;
        if (_phase == SessionPhase.Idle)
        {
            StartStopButton.Content = "开始翻译";
            StartStopButton.Style = (Style)FindResource("PrimaryButton");
        }
        else if (_phase == SessionPhase.Stopping)
        {
            StartStopButton.Content = "结束中…";
            StartStopButton.IsEnabled = false;
        }
        else
        {
            StartStopButton.Content = "停止翻译";
            StartStopButton.Style = (Style)FindResource("StopButton");
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        var draft = _settings.Clone();
        _languages.Read(draft);
        var dialog = new SettingsWindow(draft) { Owner = this };
        var accepted = dialog.ShowDialog() == true;
        _settings.SettingsWindowBounds = draft.SettingsWindowBounds;
        if (!accepted)
        {
            SettingsStore.Save(_settings);
            return;
        }
        var wasRunning = _phase != SessionPhase.Idle;
        _settings.ProviderLanguages = dialog.Edited.ProviderLanguages;
        _settings.DoubaoUrl = dialog.Edited.DoubaoUrl;
        _settings.DoubaoResourceId = dialog.Edited.DoubaoResourceId;
        _settings.DoubaoHotwords = dialog.Edited.DoubaoHotwords;
        _settings.DoubaoGlossary = dialog.Edited.DoubaoGlossary;
        _settings.UseDoubao = dialog.Edited.UseDoubao;
        _settings.DoubaoKey = dialog.Edited.DoubaoKey;
        _settings.UseTrtc = dialog.Edited.UseTrtc;
        _settings.TrtcAppId = dialog.Edited.TrtcAppId;
        _settings.TrtcSdkKey = dialog.Edited.TrtcSdkKey;
        _settings.TrtcSecretId = dialog.Edited.TrtcSecretId;
        _settings.TrtcSecretKey = dialog.Edited.TrtcSecretKey;
        _settings.UseTencent = dialog.Edited.UseTencent;
        _settings.TencentAppId = dialog.Edited.TencentAppId;
        _settings.TencentKey = dialog.Edited.TencentKey;
        _settings.ApiKey = dialog.Edited.ApiKey;
        _settings.WorkspaceId = dialog.Edited.WorkspaceId;
        _settings.BailianModel = dialog.Edited.BailianModel;
        _settings.BaseUrl = dialog.Edited.BaseUrl;
        _settings.Region = dialog.Edited.Region;
        _settings.SilenceDurationMs = dialog.Edited.SilenceDurationMs;
        _settings.VadSensitivity = dialog.Edited.VadSensitivity;
        _settings.HotwordsText = dialog.Edited.HotwordsText;
        _settings.SourceLanguage = dialog.Edited.SourceLanguage;
        _settings.TargetLanguage = dialog.Edited.TargetLanguage;
        _settings.AlwaysOnTop = dialog.Edited.AlwaysOnTop;

        var saved = SettingsStore.Save(_settings);
        ApplyTopmost();
        _languages.Load(_settings);
        ShowModelChip();
        UpdateStartButton();

        if (wasRunning && saved)
        {
            ShowBanner("设置已保存；部分参数将在下次开始翻译时生效。", isError: false);
        }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        _captions.Reset();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        var lines = _captions.GetSnapshot().Entries;
        if (lines.Count == 0)
        {
            return;
        }

        var text = string.Join("\n\n", lines.Select(l =>
            $"[{l.CreatedAt:HH:mm:ss}] 原文：{l.FullSource}\n译文：{l.TranslationText + l.TranslationPending}"));
        try
        {
            Clipboard.SetText(text);
            ShowBanner("字幕已复制到剪贴板。", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner("复制失败：" + ex.Message, isError: true);
        }
    }

    private void DismissError_Click(object sender, RoutedEventArgs e) => HideBanner();

    private void ShowBanner(string text, bool isError)
    {
        Dispatcher.InvokeAsync(() =>
        {
            ErrorText.Text = text;
            ErrorBanner.Background = isError
                ? (Brush)FindResource("DangerBrush")
                : (Brush)FindResource("SurfaceBrush");
            ErrorBanner.BorderBrush = isError
                ? (Brush)FindResource("DangerBrush")
                : (Brush)FindResource("BorderBrushKey");
            ErrorText.Foreground = isError ? Brushes.White : (Brush)FindResource("SubTextBrush");
            ErrorBanner.Visibility = Visibility.Visible;
        });
    }

    private void HideBanner() => Dispatcher.InvokeAsync(() => ErrorBanner.Visibility = Visibility.Collapsed);

    // ------------------------------------------------------------------ 会话事件

    private void OnSessionStatus(TranslationStatus status)
    {
        Dispatcher.InvokeAsync(() =>
        {
            var previous = _phase;
            _phase = status.Phase;

            StatusText.Text = status.Message;
            StatusDot.Fill = status.Phase switch
            {
                SessionPhase.Running => _okBrush,
                SessionPhase.Connecting => _warnBrush,
                SessionPhase.Stopping => _warnBrush,
                _ => _errorBrush,
            };
            if (status.Phase == SessionPhase.Idle && status.Error == null)
            {
                StatusDot.Fill = _idleBrush;
            }

            if (!string.IsNullOrEmpty(status.Error))
            {
                ShowBanner(status.Error, isError: true);
            }

            if (previous != status.Phase)
            {
                UpdateStartButton();
            }
            if (_showUsageOnStop && status.Phase == SessionPhase.Idle && !_exiting)
            {
                _showUsageOnStop = false;
                MessageBox.Show(this, FormatUsage(status), "本次翻译用量", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        });
    }

    private static string FormatUsage(TranslationStatus status)
    {
        if (status.UseDoubao)
        {
            var bill = status.DoubaoUsage;
            var details = new List<string>
            {
                bill is { HasTokens: true } ? $"豆包同传分项合计 {bill.Total:#,0.###} Token" : "豆包同传未返回 Token 用量。"
            };
            if (bill?.InputAudio is decimal input) details.Add($"输入音频　{input:#,0.###} Token");
            if (bill?.OutputText is decimal text) details.Add($"输出文本　{text:#,0.###} Token");
            if (bill?.OutputAudio is decimal audio) details.Add($"输出音频　{audio:#,0.###} Token");
            if (bill is { DurationMs: > 0 }) details.Add($"服务端上报音频时长　{bill.DurationMs / 1000m:0.###} 秒");
            details.Add($"本机已发送音频约 {status.AudioSeconds} 秒。");
            if (status.UsageMayBeIncomplete || status.Error != null) details.Add("本次统计可能不完整。");
            details.Add("实际计费以火山引擎账单为准。");
            return string.Join("\n", details);
        }
        if (status.UseTencent)
        {
            return $"腾讯云 TRTC 按时长计费，不提供 Token 统计。\n本机已发送音频约 {status.AudioSeconds} 秒。\n实际计费时长以腾讯云账单为准。";
        }
        if (status.Usage is not { } usage)
        {
            return "阿里云百炼未返回本次 Token 用量，无法确认消耗。";
        }

        var lines = new List<string> { $"阿里云百炼已上报 {usage.Total:N0} Token" };
        void Add(string label, long? value)
        {
            if (value.HasValue) lines.Add($"{label}：{value:N0}");
        }
        Add("\n输入 Token", usage.Input);
        Add("　文本", usage.InputText);
        Add("　音频", usage.InputAudio);
        Add("　图片", usage.InputVideo);
        Add("\n输出 Token", usage.Output);
        Add("　文本", usage.OutputText);
        Add("　音频", usage.OutputAudio);
        if (status.UsageMayBeIncomplete || status.Error != null)
            lines.Add("\n统计可能不完整，实际用量以百炼账单为准。");
        return string.Join("\n", lines);
    }

    private void OnCaptionsChanged(CaptionSnapshot snapshot)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _desktop?.RenderSnapshot(snapshot);
            var incoming = snapshot.Entries.ToDictionary(e => e.Sequence);

            // 删除已不在快照中的条目（超出上限时从头部裁剪）。
            for (var i = _items.Count - 1; i >= 0; i--)
            {
                if (!incoming.ContainsKey(_items[i].Sequence))
                {
                    _itemsById.Remove(_items[i].Sequence);
                    _items.RemoveAt(i);
                }
            }

            foreach (var line in snapshot.Entries)
            {
                if (_itemsById.TryGetValue(line.Sequence, out var existing))
                {
                    existing.Update(line);
                }
                else
                {
                    var added = new CaptionItemViewModel(line);
                    _itemsById[line.Sequence] = added;
                    _items.Add(added);
                }
            }

            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            CaptionCountText.Text = _items.Count + " 条字幕";

            if (AutoFollowCheck.IsChecked == true && _items.Count > 0)
            {
                CaptionScroll.ScrollToEnd();
            }
        });
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var level = Math.Clamp(_session.InputLevel * 110, 0, 1);
        LevelFill.Width = 72 * level;

        var status = _session.GetStatus();
        if (status.AudioSeconds != _lastAudioSeconds)
        {
            _lastAudioSeconds = status.AudioSeconds;
            TimeText.Text = $"{status.AudioSeconds / 60:00}:{status.AudioSeconds % 60:00}";
        }
    }

    // ------------------------------------------------------------------ 退出

    private void RestoreWindow()
    {
        if (_exiting) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async void ExitFromTray()
    {
        if (_exiting) return;
        _exiting = true;
        IsEnabled = false;
        try
        {
            _session.Stop();
            await _session.WaitForIdleAsync(9000);
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
        }

        SavePlacement();
        base.OnClosing(e);
    }

    private void SchedulePlacementSave()
    {
        if (!IsLoaded || _exiting) return;
        _placementTimer.Stop();
        _placementTimer.Start();
    }

    private void SavePlacement()
    {
        _placementTimer.Stop();
        var bounds = RestoreBounds;
        if (!bounds.IsEmpty)
        {
            if (WindowState != WindowState.Minimized)
                _settings.MainMaximized = WindowState == WindowState.Maximized;
            _settings.WindowWidth = bounds.Width;
            _settings.WindowHeight = bounds.Height;
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            SettingsStore.Save(_settings);
        }
    }
}
