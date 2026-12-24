using System.Windows;
using System.Windows.Threading;

namespace LiveTranslate.App;

public partial class App : Application
{
    private Mutex? _instance;
    private EventWaitHandle? _show;
    private RegisteredWaitHandle? _activation;

    protected override void OnExit(ExitEventArgs e)
    {
        _activation?.Unregister(null);
        _show?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    public App()
    {
        DispatcherUnhandledException += OnUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _instance = new Mutex(false, @"Local\LiveTranslate.Desktop", out var first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LiveTranslate.Show");
        if (!first) { _show.Set(); Shutdown(); return; }
        base.OnStartup(e);
        try { ChromeExtension.RepairHost(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        MainWindow = new MainWindow();
        MainWindow.Show();
        _activation = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.InvokeAsync(() =>
        {
            MainWindow.Show();
            if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
            MainWindow.Activate();
        }), null, Timeout.Infinite, false);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"发生未处理的错误：\n{e.Exception.Message}", "实时翻译字幕", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
