using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace UNotes.App;

/// <summary>
/// Test runs set UNOTES_HIDDEN_WINDOW=1 to render normally without appearing on screen, in the taskbar, or taking focus.
/// (A separate Win32 desktop cannot do this: the compositor draws only the active one.)
/// </summary>
internal static class HiddenWindow
{
    public static bool Requested => Environment.GetEnvironmentVariable("UNOTES_HIDDEN_WINDOW") == "1";

    public static void Show(Window window)
    {
        nint hwnd = WindowNative.GetWindowHandle(window);
        int cloaked = 1;
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, DwmwaCloak, ref cloaked, sizeof(int)));
        window.AppWindow.IsShownInSwitchers = false;
        window.AppWindow.Show(activateWindow: false);
    }

    private const int DwmwaCloak = 13;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
