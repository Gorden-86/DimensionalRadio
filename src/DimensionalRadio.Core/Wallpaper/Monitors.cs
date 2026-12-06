using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>一块显示器。Index 跟壁纸设置里的数字是同一套编号，0 是主屏。</summary>
public sealed record MonitorBounds(int Index, int Left, int Top, int Width, int Height)
{
    /// <summary>设置页下拉里显示的名字。</summary>
    public string Label => Index == 0
        ? $"主显示器 · {Width}×{Height}"
        : $"显示器 {Index + 1} · {Width}×{Height}";
}/// <summary>
/// 接在这台机器上的显示器。壁纸后端和设置界面共用这一套编号，
/// 免得界面里选"显示器 2"落到另一块屏上。
/// </summary>
public static class Monitors
{
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    /// <summary>按编号排好的显示器，第 0 项永远是主屏。</summary>
    public static IReadOnlyList<MonitorBounds> All()
    {
        // 主屏左上角就落在虚拟桌面原点上，宽高直接问系统 —— 比在枚举列表里猜哪个是主屏靠谱。
        var primary = new MonitorBounds(0, 0, 0, GetSystemMetrics(SmCxScreen), GetSystemMetrics(SmCyScreen));

        var others = new List<NativeRect>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (_, _, rect, _) =>
        {
            if (rect == IntPtr.Zero) return true;

            var bounds = Marshal.PtrToStructure<NativeRect>(rect);

            // 原点那块就是主屏，剩下的才是 1、2……
            if (bounds.Left != 0 || bounds.Top != 0) others.Add(bounds);
            return true;
        }, IntPtr.Zero);

        var list = new List<MonitorBounds>(others.Count + 1) { primary };

        for (var index = 0; index < others.Count; index++)
        {
            var bounds = others[index];
            list.Add(new MonitorBounds(index + 1, bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top));
        }

        return list;
    }

    /// <summary>按编号取一块显示器，编号超出范围就用主屏。</summary>
    public static MonitorBounds Of(int index)
    {
        var all = All();

        return index >= 0 && index < all.Count ? all[index] : all[0];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumMonitorsDelegate(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, EnumMonitorsDelegate callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
