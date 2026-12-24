using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace LiveTranslate.App;

internal static class ChromeExtensionsPage
{
    internal const string Address = "chrome://extensions/";

    private delegate bool WindowCallback(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nuint key, nint flags);

    internal static async Task<bool> OpenAsync(CancellationToken token)
    {
        // Chrome can discard chrome:// URLs passed on the command line. Only navigate
        // a newly created Chrome window with a focused, empty address bar.
        var existing = new HashSet<nint>();
        if (!EnumWindows((hwnd, _) => existing.Add(hwnd), 0)) return false;
        using var chrome = Process.Start(new ProcessStartInfo("chrome.exe", "--new-window")
        {
            UseShellExecute = true
        });
        return await Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                await Task.Delay(120, token);
                var hwnd = GetForegroundWindow();
                if (hwnd == 0 || existing.Contains(hwnd)) continue;
                try
                {
                    var window = AutomationElement.FromHandle(hwnd);
                    if (window.Current.ClassName != "Chrome_WidgetWin_1") continue;
                    using var process = Process.GetProcessById(window.Current.ProcessId);
                    if (!process.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase)) continue;
                    var bar = window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ClassNameProperty, "OmniboxViewViews"));
                    if (bar == null || !bar.Current.HasKeyboardFocus ||
                        !bar.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)) continue;
                    var value = (ValuePattern)pattern;
                    if (value.Current.Value.Length != 0) return false;
                    token.ThrowIfCancellationRequested();
                    value.SetValue(Address);
                    if (GetForegroundWindow() != hwnd || !bar.Current.HasKeyboardFocus ||
                        value.Current.Value != Address) return false;
                    // Send Enter only to that window, without global key injection or clipboard use.
                    PostMessage(hwnd, 0x100, 13, 0x001c0001);
                    PostMessage(hwnd, 0x101, 13, unchecked((int)0xc01c0001));
                    for (var j = 0; j < 20; j++)
                    {
                        await Task.Delay(100, token);
                        if (value.Current.Value == Address.TrimEnd('/')) return true;
                    }
                    return false;
                }
                catch (ElementNotAvailableException) { }
            }
            return false;
        }, token);
    }
}
