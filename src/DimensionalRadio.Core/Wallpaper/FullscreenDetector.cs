using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 前台全屏应用检测：使用 Windows 原生 SHQueryUserNotificationState，
/// 精准识别全屏游戏与全屏视频，避免把普通最大化窗口（如 QQ 音乐、浏览器或自动隐藏任务栏下的窗口）误判为全屏。
/// </summary>
public static class FullscreenDetector
{
    private const int QunsNotPresent = 1;
    private const int QunsBusy = 2;
    private const int QunsRunningD3DFullScreen = 3;
    private const uint MonitorDefaultToNearest = 2;
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExLayered = 0x00080000L;

    public static bool IsForegroundFullscreen()
    {
        if (SHQueryUserNotificationState(out var state) != 0) return false;
        // 锁屏、息屏、屏保或切换用户时直接暂停壁纸，节省 GPU 与电量。
        if (state == QunsNotPresent) return true;
        if (state is not (QunsBusy or QunsRunningD3DFullScreen)) return false;

        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == Environment.ProcessId) return false;

        // 排除桌面/任务栏本身。
        var clsBuf = new StringBuilder(64);
        GetClassName(hwnd, clsBuf, clsBuf.Capacity);
        var cls = clsBuf.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;

        // 排除“假全屏”透明鼠标穿透覆盖层（如 NVIDIA Overlay / 录屏浮层等），它们铺满屏幕但并非真正全屏应用。
        var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((exStyle & WsExTransparent) != 0 && (exStyle & WsExLayered) != 0) return false;

        return CoversMonitor(hwnd);
    }

    private static bool CoversMonitor(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) return false;
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return false;

        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;

        var m = info.rcMonitor;
        return rect.Left <= m.Left + 2 && rect.Top <= m.Top + 2
               && rect.Right >= m.Right - 2 && rect.Bottom >= m.Bottom - 2;
    }

    /// <summary>采集当前前台窗口与系统通知状态，用于排查全屏误判或任务栏隐藏来源。</summary>
    public static string DescribeForeground()
    {
        var hwnd = GetForegroundWindow();
        var qunsOk = SHQueryUserNotificationState(out var quns) == 0;
        if (hwnd == IntPtr.Zero) return $"quns={(qunsOk ? quns : -1)}, hwnd=0";

        GetWindowThreadProcessId(hwnd, out var pid);
        var procName = "?";
        try { procName = Process.GetProcessById((int)pid).ProcessName; } catch { }

        var clsBuf = new StringBuilder(128);
        GetClassName(hwnd, clsBuf, clsBuf.Capacity);

        var titleBuf = new StringBuilder(256);
        GetWindowText(hwnd, titleBuf, titleBuf.Capacity);

        GetWindowRect(hwnd, out var r);
        return $"quns={(qunsOk ? quns : -1)}, hwnd=0x{hwnd.ToInt64():X}, pid={pid}({procName}), class=\"{clsBuf}\", title=\"{titleBuf}\", rect=({r.Left},{r.Top},{r.Right - r.Left}x{r.Bottom - r.Top})";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
}
