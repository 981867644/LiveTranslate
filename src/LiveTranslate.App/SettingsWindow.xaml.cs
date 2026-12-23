using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LiveTranslate.Core;
using LiveTranslate.Core.Protocol;

namespace LiveTranslate.App;

public partial class SettingsWindow : Window
{
    private readonly LanguagePicker _languages;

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
        ProviderCombo.SelectedIndex = settings.UseDoubao ? 2 : settings.UseTencent ? 1 : 0;
        DoubaoUrlBox.Text = settings.DoubaoUrl ?? "";
        DoubaoUrlBox.ToolTip = AppSettings.DefaultDoubaoUrl;
        DoubaoResourceBox.Text = settings.DoubaoResourceId ?? "";
        DoubaoHotwordsBox.Text = settings.DoubaoHotwords ?? "";
        DoubaoGlossaryBox.Text = settings.DoubaoGlossary ?? "";
        TencentId.Text = settings.TencentAppId;
        DoubaoKeyBox.Password = settings.DoubaoKey ?? "";
        TencentKeyBox.Password = settings.TencentKey ?? "";

        ApiKeyBox.Password = settings.ApiKey ?? string.Empty;
        ApiKeyText.Text = settings.ApiKey ?? string.Empty;
        WorkspaceBox.Text = settings.WorkspaceId ?? string.Empty;
        BaseUrlBox.Text = settings.BaseUrl ?? string.Empty;
        HotwordsBox.Text = settings.HotwordsText ?? string.Empty;
        SensitivitySlider.Value = settings.VadSensitivity;
        AlwaysOnTopCheck.IsChecked = settings.AlwaysOnTop;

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

    private void ResetProvider_Click(object sender, RoutedEventArgs e)
    {
        var name = ((ComboBoxItem)ProviderCombo.SelectedItem).Content;
        if (MessageBox.Show(this, $"初始化「{name}」将清空该模型的凭据和自填内容，并恢复默认语言及参数。\n点击设置页的“保存”后生效。是否继续？",
            "初始化模型", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        ResetProvider();
    }

    private void ResetProvider()
    {
        var defaults = new AppSettings();
        defaults.SwitchProvider(ProviderCombo.SelectedIndex);
        if (defaults.UseDoubao)
        {
            DoubaoKeyBox.Clear();
            DoubaoUrlBox.Clear();
            DoubaoResourceBox.Clear();
            DoubaoHotwordsBox.Clear();
            DoubaoGlossaryBox.Clear();
        }
        else if (defaults.UseTencent)
        {
            TencentId.Clear();
            TencentKeyBox.Clear();
        }
        else
        {
            ApiKeyBox.Clear();
            ApiKeyText.Clear();
            ShowKeyCheck.IsChecked = false;
            ApiKeyText.Visibility = Visibility.Collapsed;
            ApiKeyBox.Visibility = Visibility.Visible;
            WorkspaceBox.Clear();
            BaseUrlBox.Clear();
            RegionCombo.SelectedItem = RegionCombo.Items.OfType<ComboBoxItem>()
                .First(item => (string?)item.Tag == defaults.Region);
            HotwordsBox.Text = defaults.HotwordsText;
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
        Edited.TencentAppId = TencentId.Text.Trim();
        Edited.TencentKey = TencentKeyBox.Password.Trim();
        Edited.ApiKey = ReadApiKey().Trim();
        Edited.WorkspaceId = WorkspaceBox.Text.Trim();
        Edited.BaseUrl = BaseUrlBox.Text.Trim();
        Edited.Region = (RegionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "cn-beijing";
        _languages.Read(Edited);
        Edited.SilenceDurationMs = SilenceCombo.SelectedItem is int silence ? silence : 800;
        Edited.VadSensitivity = Math.Round(SensitivitySlider.Value, 2);
        Edited.HotwordsText = HotwordsBox.Text;
        Edited.AlwaysOnTop = AlwaysOnTopCheck.IsChecked == true;
        Edited.Normalize();

        DialogResult = true;
        Close();
    }
}
