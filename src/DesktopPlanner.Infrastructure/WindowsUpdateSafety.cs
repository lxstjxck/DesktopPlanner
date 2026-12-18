using System.Runtime.InteropServices;
using System.Text;

namespace DesktopPlanner.Infrastructure;

public static class WindowsUpdateSafety
{
    public static bool IsIdleFor(TimeSpan minimum)
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        // Both Win32 counters are 32-bit uptime ticks. A future input tick is unsafe.
        return GetLastInputInfo(ref input)
            && unchecked((int)((uint)Environment.TickCount - input.Tick)) >= minimum.TotalMilliseconds;
    }

    public static bool IsFullscreenOrPresenting()
    {
        // Shell detects exclusive Direct3D and presentation modes. Geometry also
        // covers borderless fullscreen windows on other monitors.
        if (SHQueryUserNotificationState(out var state) != 0
            || state is NotificationState.Busy or NotificationState.RunningDirect3DFullscreen or NotificationState.PresentationMode)
            return true;
        var foreground = GetForegroundWindow();
        if (CoversMonitor(foreground, foreground: true)) return true;
        // Enumeration stops at the first visible fullscreen window.
        return !EnumWindows((window, _) => window == foreground || !CoversMonitor(window, foreground: false), 0);
    }

    private static bool CoversMonitor(nint window, bool foreground)
    {
        if (window == 0 || window == GetShellWindow() || !IsWindowVisible(window) || IsIconic(window)) return false;
        const int dwmwaCloaked = 14;
        if (DwmGetWindowAttribute(window, dwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var name = new StringBuilder(64);
        if (GetClassName(window, name, name.Capacity) == 0) return foreground;
        if (name.ToString() is "Progman" or "WorkerW") return false;
        var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var origin = new Point();
        if (!GetMonitorInfo(MonitorFromWindow(window, 2), ref monitor)
            || !GetClientRect(window, out var client) || !ClientToScreen(window, ref origin))
            return foreground;
        return origin.X <= monitor.Bounds.Left && origin.Y <= monitor.Bounds.Top
            && origin.X + client.Right >= monitor.Bounds.Right && origin.Y + client.Bottom >= monitor.Bounds.Bottom;
    }

    private enum NotificationState { Busy = 2, RunningDirect3DFullscreen = 3, PresentationMode = 4 }
    [return: MarshalAs(UnmanagedType.Bool)] private delegate bool EnumWindow(nint window, nint parameter);
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { internal uint Size, Tick; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { internal uint Size; internal Rect Bounds, Work; internal uint Flags; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInput input);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out NotificationState state);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindow callback, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint window, ref Point point);
}
