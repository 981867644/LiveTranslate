using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LiveTranslate.Core;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.App;

public partial class SettingsWindow : Window
{
    private readonly LanguagePicker _languages;

    private CancellationTokenSource? _installCheck;
    private ChromeInstallGuide? _guide;

    protected override void OnClosed(EventArgs e)
    {
        _installCheck?.Cancel();
        base.OnClosed(e);
    }

    private async void InstallChrome_Click(object sender, RoutedEventArgs e)
    {
        InstallHint.Visibility = Visibility.Visible;
        _installCheck?.Cancel();
        _guide?.Close();
        using var check = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _installCheck = check;
        try
        {
            var directory = ChromeExtension.Install();
            InstallHint.Text = "正在打开 Chrome 扩展管理页…";
            var installed = ChromeExtension.WaitForInstallAsync(check.Token);
            var opened = false;
            try
            {
                opened = await ChromeExtensionsPage.OpenAsync(check.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
            if (check.IsCancellationRequested) return;
            InstallHint.Text = "请按置顶提示完成安装。扩展目录：" + directory;
            _guide = new ChromeInstallGuide(directory, opened) { Owner = this };
            _guide.Closed += (_, _) => _guide = null;
            _guide.Show();
            if (await installed && !check.IsCancellationRequested)
            {
                InstallHint.Text = "扩展已加载。在目标网页点击扩展图标即可连接。";
                _guide?.ShowSuccess();
            }
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested) { }
        catch (Exception ex)
        {
            check.Cancel();
            InstallHint.Text = "扩展准备失败：" + ex.Message;
        }
        finally
        {
            if (_installCheck == check) _installCheck = null;
        }
    }

    private void SettingsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var form = (ScrollViewer)sender;
        if (form.ScrollableHeight <= 0 || e.Delta == 0) return;

        // Let multiline editors scroll until they reach the edge in this direction.
        var current = e.OriginalSource as Visual;
        while (current != null && current != form)
        {
            if (current is ComboBox { IsDropDownOpen: true }) return;
            if (current is ScrollViewer inner &&
                (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight))
                return;

            current = VisualTreeHelper.GetParent(current) as Visual;
        }

        // Popup content has a separate visual tree.
        if (current != form) return;
        e.Handled = true;
        form.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent
        });
    }

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        Edited = settings;
        if (settings.SettingsWindowBounds is { } bounds)
        {
            Width = Math.Clamp(bounds.Width, MinWidth, SystemParameters.VirtualScreenWidth);
            Height = Math.Clamp(bounds.Height, MinHeight, SystemParameters.VirtualScreenHeight);
            if (WindowPlacement.Visible(bounds.Left, bounds.Top, Width))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = bounds.Left;
                Top = bounds.Top;
            }
            if (bounds.Maximized) WindowState = WindowState.Maximized;
        }
        ProviderCombo.SelectedIndex = settings.UseDoubao ? 2 : settings.UseTrtc ? 3 : settings.UseTencent ? 1 : 0;
        DoubaoUrlBox.Text = settings.DoubaoUrl ?? "";
        DoubaoUrlBox.ToolTip = AppSettings.DefaultDoubaoUrl;
        DoubaoResourceBox.Text = settings.DoubaoResourceId ?? "";
        DoubaoHotwordsBox.Text = settings.DoubaoHotwords ?? "";
        DoubaoGlossaryBox.Text = settings.DoubaoGlossary ?? "";
        TrtcAppIdBox.Text = settings.TrtcAppId ?? "";
        TrtcSdkKeyBox.Password = settings.TrtcSdkKey ?? "";
        TrtcSecretIdBox.Password = settings.TrtcSecretId ?? "";
        TrtcSecretKeyBox.Password = settings.TrtcSecretKey ?? "";
        TencentId.Text = settings.TencentAppId;
        DoubaoKeyBox.Password = settings.DoubaoKey ?? "";
        TencentKeyBox.Password = settings.TencentKey ?? "";

        ApiKeyBox.Password = settings.ApiKey ?? string.Empty;
        ApiKeyText.Text = settings.ApiKey ?? string.Empty;
        WorkspaceBox.Text = settings.WorkspaceId ?? string.Empty;
        BailianModelBox.Text = settings.BailianModel;
        BaseUrlBox.Text = settings.BaseUrl ?? string.Empty;
        HotwordsBox.Text = settings.HotwordsText ?? string.Empty;
        SensitivitySlider.Value = settings.VadSensitivity;

        foreach (var item in RegionCombo.Items.OfType<ComboBoxItem>())
        {
            if ((string?)item.Tag == settings.Region)
            {
                RegionCombo.SelectedItem = item;
                break;
            }
        }

        _languages = new(SourceLanguageCombo, TargetLanguageCombo);
        _languages.Load(Edited);
        ProviderCombo.SelectionChanged += (_, _) =>
        {
            if (ProviderCombo.SelectedIndex < 0) return;
            _languages.Read(Edited);
            Edited.SwitchProvider(ProviderCombo.SelectedIndex);
            _languages.Load(Edited);
        };
        SilenceCombo.SelectedItem = settings.SilenceDurationMs;
        SourceInitialized += (_, _) => WindowTheme.EnableDarkTitleBar(this);
    }

    /// <summary>编辑后的设置副本；仅在用户点击"保存"后由主窗口应用。</summary>
    public AppSettings Edited { get; }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void ShowKeyCheck_Click(object sender, RoutedEventArgs e)
    {
        if (ShowKeyCheck.IsChecked == true)
        {
            ApiKeyText.Text = ApiKeyBox.Password;
            ApiKeyBox.Visibility = Visibility.Collapsed;
            ApiKeyText.Visibility = Visibility.Visible;
        }
        else
        {
            ApiKeyBox.Password = ApiKeyText.Text;
            ApiKeyText.Visibility = Visibility.Collapsed;
            ApiKeyBox.Visibility = Visibility.Visible;
        }
    }

    private string ReadApiKey() => ShowKeyCheck.IsChecked == true ? ApiKeyText.Text : ApiKeyBox.Password;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        var bounds = RestoreBounds;
        if (!bounds.IsEmpty)
            Edited.SettingsWindowBounds = new(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                WindowState == WindowState.Maximized);
        base.OnClosing(e);
    }

    private void ResetTranslationOptions_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        defaults.SwitchProvider(ProviderCombo.SelectedIndex);
        if (!defaults.UseDoubao && !defaults.UseTencent && !defaults.UseTrtc)
        {
            SensitivitySlider.Value = defaults.VadSensitivity;
            SilenceCombo.SelectedItem = defaults.SilenceDurationMs;
        }
        _languages.Load(defaults);
        _languages.Read(Edited);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OpenTrtcHelp(object sender, RoutedEventArgs e)
    {
        var url = (string)((Button)sender).Tag;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { MessageBox.Show(this, url, "请在浏览器打开"); }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Edited.DoubaoKey = DoubaoKeyBox.Password.Trim();
        Edited.DoubaoUrl = DoubaoUrlBox.Text.Trim();
        Edited.DoubaoResourceId = DoubaoResourceBox.Text.Trim();
        Edited.DoubaoHotwords = DoubaoHotwordsBox.Text;
        Edited.DoubaoGlossary = DoubaoGlossaryBox.Text;
        if (Edited.UseDoubao)
        {
            try { Edited.ValidateDoubaoSettings(); }
            catch (ArgumentException ex)
            {
                MessageBox.Show(this, ex.Message, "豆包同传设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        Edited.TrtcAppId = TrtcAppIdBox.Text.Trim();
        Edited.TrtcSdkKey = TrtcSdkKeyBox.Password.Trim();
        Edited.TrtcSecretId = TrtcSecretIdBox.Password.Trim();
        Edited.TrtcSecretKey = TrtcSecretKeyBox.Password.Trim();
        Edited.TencentAppId = TencentId.Text.Trim();
        Edited.TencentKey = TencentKeyBox.Password.Trim();
        Edited.ApiKey = ReadApiKey().Trim();
        Edited.WorkspaceId = WorkspaceBox.Text.Trim();
        Edited.BailianModel = BailianModelBox.Text;
        Edited.BaseUrl = BaseUrlBox.Text.Trim();
        Edited.Region = (RegionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "cn-beijing";
        _languages.Read(Edited);
        Edited.SilenceDurationMs = SilenceCombo.SelectedItem is int silence ? silence : 800;
        Edited.VadSensitivity = Math.Round(SensitivitySlider.Value, 2);
        Edited.HotwordsText = HotwordsBox.Text;
        Edited.Normalize();

        DialogResult = true;
        Close();
    }
}
