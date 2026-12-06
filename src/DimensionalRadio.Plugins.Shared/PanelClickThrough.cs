// 桌面挂件共用的点击穿透：开着的时候整窗挂 WS_EX_TRANSPARENT，鼠标落到桌面；
// 光标移到锁钮上再把样式摘掉，让那一下点得中。跨进程只能靠这个样式，WM_NCHITTEST 的
// HTTRANSPARENT 只在同线程里往下递，桌面上别的程序收不到。
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DimensionalRadio.Plugins.Shared;

internal static class PanelClickThrough
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;

    /// <summary>
    /// 给窗口挂上穿透开关。isInteractive 用窗口内坐标判断是不是锁钮这类控件，
    /// enabled 返回当前该不该穿透。光标每 20ms 看一次，在控件上就放行，别处整窗透掉。
    /// onHover 只在穿透期间报控件悬停状态：整窗透掉以后收不到鼠标消息，
    /// 钮的亮灭只能靠这份轮询，别指望 WPF 的 MouseEnter/MouseLeave。
    /// </summary>
    public static void Attach(Window window, Func<Point, bool> isInteractive, Func<bool> enabled,
        Action<bool>? onHover = null)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        var timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };

        var transparent = false;

        void Apply(bool on)
        {
            if (on == transparent) return;

            transparent = on;
            var style = GetWindowLong(handle, GwlExStyle);
            style = on ? style | WsExTransparent : style & ~WsExTransparent;
            SetWindowLong(handle, GwlExStyle, style);
        }

        timer.Tick += (_, _) =>
        {
            if (!enabled())
            {
                Apply(false);
                return;
            }

            if (!GetCursorPos(out var cursor))
            {
                onHover?.Invoke(false);
                Apply(true);
                return;
            }

            var over = isInteractive(window.PointFromScreen(new Point(cursor.X, cursor.Y)));
            onHover?.Invoke(over);
            Apply(!over);
        };

        window.Loaded += (_, _) => timer.Start();
        window.Closed += (_, _) =>
        {
            timer.Stop();
            Apply(false);
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
