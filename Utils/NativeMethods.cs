using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GeminiLiveSubtitles.Utils;

public static class NativeMethods
{
    public const uint WDA_NONE = 0x00000000;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    public static bool ApplyCaptureExclusion(Window window, bool exclude)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero) return false;
        return SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
    }
}
