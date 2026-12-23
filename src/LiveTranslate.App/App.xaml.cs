using System.Windows;
using System.Windows.Threading;

namespace LiveTranslate.App;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"发生未处理的错误：\n{e.Exception.Message}", "实时翻译字幕", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
