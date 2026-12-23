using System.Windows;

namespace LiveTranslate.App;

internal static class WindowPlacement
{
    // Keep enough of the title bar reachable after a monitor change.
    internal static bool Visible(double left, double top, double width) =>
        left + width >= SystemParameters.VirtualScreenLeft + 80 &&
        left <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
        top >= SystemParameters.VirtualScreenTop &&
        top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 32;
}
