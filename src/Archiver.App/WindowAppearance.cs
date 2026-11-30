// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Ideorin.Archiver.App;

internal static class WindowAppearance
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rectangle);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    // Async messages and tab changes can increase a SizeToContent dialog after
    // it was centred. Keep the footer inside the current monitor's work area.
    internal static void KeepDialogVisible(Window window)
    {
        if (!window.IsLoaded || !window.IsVisible || window.WindowState != WindowState.Normal) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info)) return;
        var dpi = VisualTreeHelper.GetDpi(window);
        window.MaxHeight = Math.Max(200, (info.Work.Bottom - info.Work.Top - 32) / dpi.DpiScaleY);
        window.MaxWidth = Math.Max(window.MinWidth, (info.Work.Right - info.Work.Left - 32) / dpi.DpiScaleX);
        if (!GetWindowRect(handle, out var rectangle)) return;
        int rightmost = Math.Max(info.Work.Left + 8, info.Work.Right - (rectangle.Right - rectangle.Left) - 8);
        int bottommost = Math.Max(info.Work.Top + 8, info.Work.Bottom - (rectangle.Bottom - rectangle.Top) - 8);
        int x = Math.Clamp(rectangle.Left, info.Work.Left + 8, rightmost);
        int y = Math.Clamp(rectangle.Top, info.Work.Top + 8, bottommost);
        if (x != rectangle.Left || y != rectangle.Top) SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0015);
    }

    internal static bool IsLight(Window window) => window.FindResource("Canvas") is SolidColorBrush brush && brush.Color.R > 160;

    internal static bool CanActivateDialog(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return handle != IntPtr.Zero && IsWindowEnabled(handle);
    }

    internal static void Apply(Window window, bool light)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        try
        {
            int dark = light ? 0 : 1;
            DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
            if (Environment.OSVersion.Version.Build >= 22000)
            {
                int caption = ColorValue(window, "Canvas"), text = ColorValue(window, "Text"), border = ColorValue(window, "Border");
                DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
                DwmSetWindowAttribute(handle, 36, ref text, sizeof(int));
                DwmSetWindowAttribute(handle, 34, ref border, sizeof(int));
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static int ColorValue(Window window, string key)
    {
        var color = ((SolidColorBrush)window.FindResource(key)).Color;
        return color.R | color.G << 8 | color.B << 16;
    }
}
