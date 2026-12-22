using System.Diagnostics;
using System.Drawing;
using Microsoft.Win32;
using RemoteDesk.Common;
using RemoteDesk.Native;

namespace RemoteDesk.Host;

internal static class MonitorEnumerator
{
    private static volatile int _layoutVersion = 1;
    private static int _consumedLayoutVersion = 1;
    private static readonly object VirtualScreenLock = new();
    private static Rectangle _cachedVirtualScreen;
    private static long _virtualScreenCachedTicks;
    private static int _virtualScreenLayoutVersion;

    static MonitorEnumerator()
    {
        try
        {
            SystemEvents.DisplaySettingsChanged += (_, _) => OnDisplaySettingsChanged();
        }
        catch
        {
            // Headless / non-interactive service sessions may not allow SystemEvents subscription
        }
    }

    internal static void OnDisplaySettingsChanged()
    {
        Interlocked.Increment(ref _layoutVersion);
        lock (VirtualScreenLock)
        {
            _virtualScreenCachedTicks = 0;
        }
    }

    public static int LayoutVersion => _layoutVersion;

    public static bool ConsumeDisplayChanged()
    {
        int current = _layoutVersion;
        int prev = Interlocked.Exchange(ref _consumedLayoutVersion, current);
        return prev != current;
    }

    public static bool ConsumeDisplayChanged(ref int lastSeenVersion)
    {
        int current = _layoutVersion;
        if (lastSeenVersion == current) return false;
        lastSeenVersion = current;
        return true;
    }

    /// <summary>列舉目前所有螢幕（實體像素座標，程序需為 Per-Monitor DPI Aware）。依位置由左至右排序。</summary>
    public static List<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref Win32.RECT rc, IntPtr data) =>
        {
            var mi = new Win32.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (!Win32.GetMonitorInfo(hMon, ref mi)) return true;
            int dpi = 96;
            try { if (Win32.GetDpiForMonitor(hMon, 0, out var dx, out _) == 0) dpi = (int)dx; } catch { }
            var friendly = GetFriendlyName(mi.szDevice);
            list.Add(new MonitorInfo(mi.szDevice, friendly, 0,
                mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height,
                (mi.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0, dpi));
            return true;
        }, IntPtr.Zero);

        // 依螢幕水平座標由左至右統一依序編號為 1, 2, 3... (避免 Windows 裝置名稱如 \\.\DISPLAY5 導致編號跳號)
        var ordered = list.OrderBy(m => m.X).ThenBy(m => m.Y).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i] = ordered[i] with { Number = i + 1 };
        }
        return ordered;
    }

    private static string GetFriendlyName(string deviceName)
    {
        try
        {
            var dd = new Win32.DISPLAY_DEVICE { cb = System.Runtime.InteropServices.Marshal.SizeOf<Win32.DISPLAY_DEVICE>() };
            if (Win32.EnumDisplayDevices(deviceName, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceString))
                return dd.DeviceString.Trim();
        }
        catch { }
        return deviceName;
    }

    public static Rectangle VirtualScreen
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            int ver = _layoutVersion;
            lock (VirtualScreenLock)
            {
                if (_virtualScreenCachedTicks != 0 &&
                    _virtualScreenLayoutVersion == ver &&
                    Stopwatch.GetElapsedTime(_virtualScreenCachedTicks, now).TotalMilliseconds < 1000.0)
                {
                    return _cachedVirtualScreen;
                }

                var fresh = new Rectangle(
                    Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN), Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
                    Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN), Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
                _cachedVirtualScreen = fresh;
                _virtualScreenCachedTicks = now;
                _virtualScreenLayoutVersion = ver;
                return fresh;
            }
        }
    }

    public static bool SameLayout(IReadOnlyList<MonitorInfo> a, IReadOnlyList<MonitorInfo> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First == p.Second);
}
