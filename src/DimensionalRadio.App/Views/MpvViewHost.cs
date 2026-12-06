using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 给 mpv 用的子窗口。mpv 只认原生句柄，WPF 控件它画不进去。
///
/// 用自建窗口类而不是内置 STATIC：类背景刷成黑色，切P 重载时不会先闪一块白。
/// </summary>
public sealed class MpvViewHost : HwndHost
{
    private const string ClassName = "DimensionalRadio.MpvPreviewHost";

    private const uint CsHRedraw = 0x0002;
    private const uint CsVRedraw = 0x0001;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;

    private static bool _classRegistered;
    private static IntPtr _backgroundBrush;
    private static WndProcDelegate? _wndProc;

    private IntPtr _hwnd;

    /// <summary>子窗口建好时给一次句柄，宿主拿它去挂 mpv。</summary>
    public event Action<IntPtr>? HandleCreated;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClass();

        _hwnd = CreateWindowEx(0, ClassName, string.Empty, WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, Math.Max(1, (int)ActualWidth), Math.Max(1, (int)ActualHeight),
            hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        HandleCreated?.Invoke(_hwnd);
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        _hwnd = IntPtr.Zero;
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;

        // 刷子要留给窗口类用，进程存活期间不能释放。
        _backgroundBrush = CreateSolidBrush(0x000000);
        _wndProc = DefWindowProcCallback;

        var description = new WndClassEx
        {
            Size = Marshal.SizeOf<WndClassEx>(),
            Style = CsHRedraw | CsVRedraw,
            WindowProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            Instance = GetModuleHandle(null),
            Background = _backgroundBrush,
            ClassName = ClassName
        };

        if (RegisterClassEx(ref description) == 0)
            DimensionalRadio.Core.RadioLog.Warn("预览窗口类注册失败，mpv 可能挂不上来");

        _classRegistered = true;
    }
    private static IntPtr DefWindowProcCallback(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam) =>
        NativeDefWindowProc(hwnd, message, wParam, lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public int Size;
        public uint Style;
        public IntPtr WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string ClassName;
        public IntPtr SmallIcon;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(uint style, string className, string windowName, uint flags,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW")]
    private static extern ushort RegisterClassEx(ref WndClassEx description);

    // 画刷在 gdi32，不在 user32。挂错 DLL 就是打开面板时弹 EntryPointNotFound。
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    // GetModuleHandle 在 kernel32，不是 user32 —— 挂错 DLL 会在第一次调用直接崩。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr NativeDefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
