using System.Windows;

namespace LiveTranslate.App;

public partial class ChromeInstallGuide : Window
{
    private readonly string _directory;

    internal ChromeInstallGuide(string directory, bool opened)
    {
        InitializeComponent();
        _directory = directory;
        if (!opened) Fallback.Visibility = Visibility.Visible;
        SourceInitialized += (_, _) => WindowTheme.EnableDarkTitleBar(this);
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 20;
            Top = area.Bottom - ActualHeight - 20;
        };
        CopyPath();
    }

    private void CopyPath()
    {
        try
        {
            Clipboard.SetText(_directory);
            Copy.Content = "路径已复制 · 再次复制";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Fallback.Visibility = Visibility.Visible;
            Fallback.Text = "请手动选择目录：" + _directory;
        }
    }

    internal void ShowSuccess()
    {
        TitleText.Text = "扩展已加载";
        Steps.Text = "在目标网页点击扩展即可连接，软件未运行时会自动启动。";
        Copy.Visibility = Fallback.Visibility = Visibility.Collapsed;
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyPath();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
