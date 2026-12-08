using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 画质对比专用双路原生窗口宿主：
/// 底层全尺寸子窗口挂「增强后」libmpv，上层嵌套裁剪子窗口挂「原画」libmpv。
/// 拖动分割线只改上层裁剪窗口的宽度，两路视频窗口尺寸始终不变，零重排零闪烁。
/// </summary>
public sealed class MpvCompareHost : HwndHost
{
    private const string ClassName = "DimensionalRadio.MpvCompareHost";

    private const uint CsHRedraw = 0x0002;
    private const uint CsVRedraw = 0x0001;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;

    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoCopyBits = 0x0100;
    private const uint SwpNoZOrder = 0x0004;

    private static readonly IntPtr HwndTop = IntPtr.Zero;

    private static bool _classRegistered;
    private static IntPtr _backgroundBrush;
    private static WndProcDelegate? _wndProc;

    private IntPtr _rootHwnd;
    private IntPtr _leftClipHwnd;
    private IntPtr _leftHwnd;
    private IntPtr _rightHwnd;

    private int _widthPx = 1;
    private int _heightPx = 1;
    private double _splitRatio = 0.5;

    /// <summary>两路视频子窗口建好后回调：(原画左侧句柄, 增强右侧句柄)。</summary>
    public event Action<IntPtr, IntPtr>? HandlesCreated;

    public double SplitRatio => _splitRatio;

    public void SetSplitRatio(double ratio)
    {
        _splitRatio = Math.Clamp(ratio, 0, 1);
        LayoutNativeWindows();
    }

    private void LayoutNativeWindows()
    {
        if (_leftClipHwnd == IntPtr.Zero || _rightHwnd == IntPtr.Zero) return;

        var splitPx = Math.Clamp((int)Math.Round(_widthPx * _splitRatio), 0, _widthPx);

        // 两路视频子窗口始终保持 (0, 0, W, H) 正坐标对齐，只改上层裁剪容器宽度。
        SetWindowPos(_rightHwnd, IntPtr.Zero, 0, 0, _widthPx, _heightPx, SwpNoActivate | SwpNoZOrder | SwpNoCopyBits);
        SetWindowPos(_leftHwnd, IntPtr.Zero, 0, 0, _widthPx, _heightPx, SwpNoActivate | SwpNoZOrder | SwpNoCopyBits);
        SetWindowPos(_leftClipHwnd, HwndTop, 0, 0, splitPx, _heightPx, SwpNoActivate | SwpNoCopyBits);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClass();

        var w = Math.Max(1, (int)Math.Round(ActualWidth));
        var h = Math.Max(1, (int)Math.Round(ActualHeight));
        _widthPx = w;
        _heightPx = h;
        var splitPx = Math.Clamp((int)Math.Round(w * _splitRatio), 0, w);

        const uint flags = WsChild | WsVisible | WsClipChildren | WsClipSiblings;

        _rootHwnd = CreateWindowEx(0, ClassName, string.Empty, flags,
            0, 0, w, h, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        _leftClipHwnd = CreateWindowEx(0, ClassName, string.Empty, flags,
            0, 0, splitPx, h, _rootHwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        _leftHwnd = CreateWindowEx(0, ClassName, string.Empty, flags,
            0, 0, w, h, _leftClipHwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        _rightHwnd = CreateWindowEx(0, ClassName, string.Empty, flags,
            0, 0, w, h, _rootHwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        SetWindowPos(_leftClipHwnd, HwndTop, 0, 0, splitPx, h, SwpNoActivate | SwpNoCopyBits);

        HandlesCreated?.Invoke(_leftHwnd, _rightHwnd);
        return new HandleRef(this, _rootHwnd);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);

        _widthPx = Math.Max(1, (int)Math.Round(rcBoundingBox.Width));
        _heightPx = Math.Max(1, (int)Math.Round(rcBoundingBox.Height));
        LayoutNativeWindows();
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        _rootHwnd = IntPtr.Zero;
        _leftClipHwnd = IntPtr.Zero;
        _leftHwnd = IntPtr.Zero;
        _rightHwnd = IntPtr.Zero;
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;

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
            DimensionalRadio.Core.RadioLog.Warn("画质对比窗口类注册失败");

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
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW")]
    private static extern ushort RegisterClassEx(ref WndClassEx description);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr NativeDefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
