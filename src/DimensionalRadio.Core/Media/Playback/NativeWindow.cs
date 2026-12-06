using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 找酷狗主窗口用的几个 user32 调用。只查询，不修改窗口状态。
/// </summary>
internal static class NativeWindow
{
    internal const int GwlExStyle = -20;

    internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll")]
    internal static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);
}
