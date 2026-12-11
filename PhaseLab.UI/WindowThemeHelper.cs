using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PhaseLab.UI;

public static class WindowThemeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    // Win32 COLORREF uses 0x00BBGGRR byte order.
    private const int DarkCaptionColor = 0x002D2D2D;   // #2D2D2D (SurfaceBrush dark)
    private const int DarkTextColor = 0x00E8E8E8;      // #E8E8E8 (TextPrimaryBrush dark)
    private const int LightCaptionColor = 0x00FFFFFF;  // #FFFFFF (SurfaceBrush light)
    private const int LightTextColor = 0x00241D1A;     // #1A1D24 (TextPrimaryBrush light)

    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    public static void ApplyTitleBarTheme(Window window, AppTheme theme)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var useDark = theme == AppTheme.Dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }

            // Windows 11 (22000+) supports explicit caption & text colors so the title bar
            // matches SurfaceBrush even if Windows accent-colored title bars are enabled.
            var captionColor = theme == AppTheme.Dark ? DarkCaptionColor : LightCaptionColor;
            var textColor = theme == AppTheme.Dark ? DarkTextColor : LightTextColor;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));

            _ = SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch
        {
            // Best-effort native title bar theming.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
