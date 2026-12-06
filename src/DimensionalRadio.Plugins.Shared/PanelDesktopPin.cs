// 桌面挂件共用的「固定于桌面」能力：
// 开启时把窗口压在 HWND_BOTTOM（所有普通窗口之下、桌面壁纸之上），
// 并拦住 WM_WINDOWPOSCHANGING 防止点击或切窗时被抬到前台，绝不遮挡工作窗口。
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DimensionalRadio.Plugins.Shared;

internal static class PanelDesktopPin
{
    private const int WmWindowPosChanging = 0x0046;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);

    /// <summary>
    /// 在窗口 SourceInitialized 里调用。返回一个刷新回调，配置变化时调一次即可立即沉底或恢复。
    /// </summary>
    public static Action Attach(Window window, Func<bool> isPinned)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return () => { };

        IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmWindowPosChanging && isPinned() && lParam != IntPtr.Zero)
            {
                var pos = Marshal.PtrToStructure<WindowPos>(lParam);
                pos.HwndInsertAfter = HwndBottom;
                pos.Flags = (pos.Flags & ~SwpNoZOrder) | SwpNoActivate;
                Marshal.StructureToPtr(pos, lParam, false);
            }
            return IntPtr.Zero;
        }

        var source = HwndSource.FromHwnd(handle);
        source?.AddHook(Hook);
        window.Closed += (_, _) => source?.RemoveHook(Hook);

        void Apply()
        {
            if (isPinned())
            {
                if (window.Topmost) window.Topmost = false;
                SetWindowPos(handle, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            }
        }

        Apply();
        return Apply;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd;
        public IntPtr HwndInsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
