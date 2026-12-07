using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 桌面壁纸窗口：挂在桌面图标下面那层 WorkerW 里，mpv 直接往这个窗口画。
///
/// 窗口有线程亲和性 —— 只有创建它的线程能销毁它。跨线程 DestroyWindow 会直接返回 false，
/// 窗口留在桌面上继续播旧视频，新窗口又插在它下面，看起来就是"切了场景但桌面没变"。
/// 所以这里自带一条带消息循环的线程，创建和销毁都排到这条线程上执行。
/// </summary>
internal sealed class DesktopWallpaperWindow : IDisposable
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_POPUP = unchecked((int)0x80000000);

    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoZorder = 0x0004;
    private const uint SwpShowWindow = 0x0040;

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;

    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOPARENTNOTIFY = 0x00100000;
    private const uint LWA_ALPHA = 0x00000002;

    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_MOUSEACTIVATE = 0x0021;

    private const uint WM_WAKE = 0x0400 + 1; // WM_APP + 1，用来唤醒消息循环
    private const uint WM_QUIT = 0x0012;
    private const uint PM_NOREMOVE = 0x0000;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwAllChildren = 0x0080;
    private static readonly IntPtr DpiAwarenessContextUnaware = new(-1);

    private const string ClassName = "DimensionalRadioWallpaper";
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    // 窗口过程必须一直有人引用。类注册完就把委托丢掉的话，GC 一收，
    // 窗口过程就指向一块回收过的内存，下一封消息进来整个进程就没了。
    private static readonly WndProcDelegate WindowProc = WndProc;
    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private static IntPtr _workerW;
    private static long _lastProbe;

    private readonly ConcurrentQueue<Action> _jobs = new();
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _window;

    public IntPtr Handle => _window;

    /// <summary>窗口还活着吗。explorer 重启会把挂它的子窗口一起带走，切场景前得先问一句。</summary>
    public bool IsAlive => _window != IntPtr.Zero && IsWindow(_window);

    /// <summary>
    /// 显示或藏起壁纸窗口。没场景的歌就藏起来，桌面露出系统壁纸，窗口本身留着 ——
    /// 销毁再重建要动 explorer 的窗口树，那是最容易和资源管理器互相卡住的地方。
    /// </summary>
    public void Show(bool visible)
    {
        if (_window == IntPtr.Zero) return;

        try
        {
            Run(() =>
            {
                if (_window != IntPtr.Zero)
                {
                    var parent = GetAncestor(_window, 1);
                    ShowWindow(_window, visible ? SwShowNoActivate : SwHide);
                    if (!visible) RedrawDesktopHost(parent);
                }
                return true;
            });
        }
        catch (WallpaperException exception)
        {
            RadioLog.Warn("壁纸窗口的显示状态没切过来", exception);
        }
    }

    /// <summary>在指定显示器创建壁纸窗口，超出范围时用主屏。窗口归内部线程所有。</summary>
    public bool Create(int screenIndex)
    {
        // 找壁纸层有可能要往 Progman 发未公开的 0x052C，那条消息会让 explorer
        // 把壁纸层拆了重建。这一步必须在调用方线程做完：塞进壁纸线程的话，
        // 它一边等 explorer 回话，explorer 一边来销毁我们挂在旧层上的窗口，
        // 两条同步消息正好互锁 —— 事件日志里 explorer 报 AppHangXProcB1 就是这么来的。
        var workerW = FindWorkerW();
        return Run(() => CreateCore(screenIndex, workerW));
    }    /// <summary>销毁窗口并停掉内部线程。</summary>
    public void Destroy()
    {
        if (_thread is null) return;

        try
        {
            Run(DestroyCore);
        }
        catch (WallpaperException)
        {
            // 线程已经卡在解码器里，窗口拆不掉就让它跟着进程一起走，别在这儿再抛。
        }

        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(500);
        _thread = null;
        _threadId = 0;
    }

    public void Dispose() => Destroy();

    private void StartThread()
    {
        using var ready = new ManualResetEventSlim();

        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();

            // 先把消息队列建出来，不然别的线程 PostThreadMessage 会失败。
            MSG probe;
            PeekMessage(out probe, IntPtr.Zero, 0, 0, PM_NOREMOVE);
            ready.Set();

            MSG message;
            while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WM_WAKE)
                {
                    while (_jobs.TryDequeue(out var job)) job();
                    continue;
                }

                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        });

        _thread.IsBackground = true;
        _thread.Name = "壁纸窗口";
        _thread.Start();
        ready.Wait();
    }

    /// <summary>
    /// 把一段活儿丢给壁纸线程，等它干完再返回。
    ///
    /// 一定要设超时：mpv 卡在解码器里时这个活儿永远不会回来，无限等下去会把调用方（经常是 UI 线程）一起冻住。
    /// </summary>
    private T Run<T>(Func<T> work, int timeoutMs = 1500)
    {
        if (_thread is null) StartThread();

        T result = default!;
        Exception? error = null;
        using var done = new ManualResetEventSlim();

        _jobs.Enqueue(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception exception)
            {
                error = exception;
            }
            finally
            {
                done.Set();
            }
        });

        PostThreadMessage(_threadId, WM_WAKE, IntPtr.Zero, IntPtr.Zero);

        if (!done.Wait(timeoutMs))
            throw new WallpaperException("壁纸窗口线程卡住了，没能及时响应");

        if (error is not null) throw error;
        return result;
    }

    private bool CreateCore(int screenIndex, IntPtr workerW)
    {
        if (workerW == IntPtr.Zero)
        {
            RadioLog.Warn("没有找到桌面壁纸层 WorkerW");
            return false;
        }

        var (left, top, width, height) = GetScreenBounds(screenIndex);
        if (width <= 0 || height <= 0)
        {
            RadioLog.Warn($"显示器 {screenIndex} 的尺寸无效");
            return false;
        }

        EnsureClassRegistered();

        // 先在自家桌面上建窗口，建完再挂到 WorkerW 上。
        _window = CreateWallpaperHwnd(left, top, width, height);
        if (_window == IntPtr.Zero)
        {
            RadioLog.Warn("创建壁纸窗口失败");
            return false;
        }

        var progman = FindWindow("Progman", null);
        var defView = progman != IntPtr.Zero ? FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) : IntPtr.Zero;

        // 1. 优先用默认 PMv2 窗口尝试挂 WorkerW → 补 WS_EX_LAYERED → 回退 Progman（DefView 之后）。
        var (actualParent, insertAfter, posFlags) = AttachToDesktop(_window, workerW, progman, defView);

        // 2. 只有当默认 PMv2 窗口连 Progman 都挂不进去时，才说明桌面宿主非 PMv2：
        //    临时切 DPI-Unaware 重建窗口再试一轮，绝不提前破坏正常的 PMv2 窗口。
        if (!IsAttachedToDesktop(actualParent, workerW, progman))
        {
            RadioLog.Warn($"默认 PMv2 窗口挂载失败（actual=0x{actualParent.ToInt64():X}），尝试以 DPI-Unaware 重建窗口重试");
            var previousDpi = TrySetThreadDpiContext(DpiAwarenessContextUnaware);
            try
            {
                DestroyWindow(_window);
                _window = CreateWallpaperHwnd(left, top, width, height);
                if (_window != IntPtr.Zero)
                {
                    (actualParent, insertAfter, posFlags) = AttachToDesktop(_window, workerW, progman, defView);
                }
            }
            finally
            {
                if (previousDpi != IntPtr.Zero) TrySetThreadDpiContext(previousDpi);
            }

            if (_window == IntPtr.Zero)
            {
                RadioLog.Warn("DPI-Unaware 重建壁纸窗口失败");
                return false;
            }
        }

        // 安全底线：若仍未挂进 WorkerW/Progman，绝不把顶层 2560x1440 窗口直接显示出来盖住桌面。
        if (!IsAttachedToDesktop(actualParent, workerW, progman))
        {
            RadioLog.Warn($"壁纸窗口未能挂载到桌面层（actual=0x{actualParent.ToInt64():X}），已销毁避免全屏遮挡");
            DestroyWindow(_window);
            _window = IntPtr.Zero;
            return false;
        }

        // 子窗口坐标是相对于父窗口（WorkerW/Progman）左上角的：多屏下副屏在主屏左侧时父窗口坐标为负，需换算回相对坐标。
        var relX = left;
        var relY = top;
        if (actualParent != IntPtr.Zero && GetWindowRect(actualParent, out var parentRect))
        {
            relX = left - parentRect.Left;
            relY = top - parentRect.Top;
        }

        SetWindowPos(_window, insertAfter, relX, relY, width, height, posFlags);

        RadioLog.Info($"壁纸窗口已创建：显示器 {screenIndex}，{width}x{height} @ ({left},{top}) → 相对 ({relX},{relY})，目标父窗口 0x{workerW.ToInt64():X}，实际父窗口 0x{actualParent.ToInt64():X}");
        return true;
    }

    private static bool IsAttachedToDesktop(IntPtr actualParent, IntPtr workerW, IntPtr progman) =>
        actualParent != IntPtr.Zero && (actualParent == workerW || actualParent == progman);

    private static (IntPtr ActualParent, IntPtr InsertAfter, uint PosFlags) AttachToDesktop(
        IntPtr window, IntPtr workerW, IntPtr progman, IntPtr defView)
    {
        var insertAfter = IntPtr.Zero;
        var posFlags = SwpNoZorder | SwpNoActivate | SwpShowWindow;

        var actualParent = TryAttach(window, workerW);
        if (actualParent == workerW) return (actualParent, insertAfter, posFlags);

        // Win11 24H2 Raised Desktop 下 Progman / 子 WorkerW 带 WS_EX_NOREDIRECTIONBITMAP，
        // 子窗口需要补 WS_EX_LAYERED 才能通过 SetParent 并参与桌面层合成。
        var workerEx = GetWindowLongPtr(workerW, GwlExStyle).ToInt64();
        RadioLog.Warn($"首次 SetParent(WorkerW 0x{workerW.ToInt64():X}, ex=0x{workerEx:X}) 未生效，actual=0x{actualParent.ToInt64():X}，尝试补 WS_EX_LAYERED");

        var ex = GetWindowLongPtr(window, GwlExStyle).ToInt64();
        SetWindowLongPtr(window, GwlExStyle, (IntPtr)(ex | WS_EX_LAYERED));
        SetLayeredWindowAttributes(window, 0, 255, LWA_ALPHA);

        actualParent = TryAttach(window, workerW);
        if (actualParent == workerW) return (actualParent, insertAfter, posFlags);

        if (progman != IntPtr.Zero && progman != workerW)
        {
            actualParent = TryAttach(window, progman);
            RadioLog.Info($"回退 SetParent(Progman 0x{progman.ToInt64():X})：actual=0x{actualParent.ToInt64():X}, defView=0x{defView.ToInt64():X}");
            if (actualParent == progman && defView != IntPtr.Zero)
            {
                insertAfter = defView;
                posFlags = SwpNoActivate | SwpShowWindow;
            }
        }

        return (actualParent, insertAfter, posFlags);
    }

    private static IntPtr CreateWallpaperHwnd(int left, int top, int width, int height)
    {
        var hwnd = CreateWindowEx(
            WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_NOPARENTNOTIFY,
            ClassName, "DimensionalRadio Wallpaper",
            WS_POPUP,
            left, top, width, height,
            IntPtr.Zero, IntPtr.Zero, GetModuleHandle(IntPtr.Zero), IntPtr.Zero);

        if (hwnd == IntPtr.Zero) return IntPtr.Zero;

        // 挂上去之前清掉 WS_POPUP 并补上 WS_CHILD：
        // 两者在 Win32 中互斥，若残留 WS_POPUP，窗口会留在顶级 Z-order 压住 Progman。
        var style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        var childStyle = (style & ~0x80000000L) | WS_CHILD;
        SetWindowLongPtr(hwnd, GwlStyle, (IntPtr)childStyle);
        return hwnd;
    }

    private static IntPtr TrySetThreadDpiContext(IntPtr context)
    {
        try
        {
            return SetThreadDpiAwarenessContext(context);
        }
        catch (EntryPointNotFoundException)
        {
            return IntPtr.Zero;
        }
    }

    private static void RedrawDesktopHost(IntPtr host)
    {
        if (host != IntPtr.Zero && IsWindow(host))
        {
            // 绝不带 RDW_UPDATENOW：跨进程向 explorer 同步发 WM_PAINT 极易在切换壁纸时互锁（AppHangXProcB1）。
            RedrawWindow(host, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwAllChildren);
        }
    }

    private static IntPtr TryAttach(IntPtr child, IntPtr parent)
    {
        SetParent(child, parent);
        return GetAncestor(child, 1); // GA_PARENT = 1，直接查真实父窗口（比 GetParent 准确，不混 owner）
    }

    private bool DestroyCore()
    {
        if (_window == IntPtr.Zero) return true;

        // 先从桌面层摘下来再销毁：explorer 正拆 WorkerW 时，销毁一个还挂在上面的子窗口
        // 会被它拉着一起等。先隐藏再挪开，最后刷新宿主防止静态壁纸残影。
        var parent = GetAncestor(_window, 1);
        ShowWindow(_window, SwHide);
        SetParent(_window, IntPtr.Zero);

        var ok = DestroyWindow(_window);
        if (!ok) RadioLog.Warn($"壁纸窗口销毁失败：0x{_window.ToInt64():X}");

        _window = IntPtr.Zero;
        RedrawDesktopHost(parent);
        return true;
    }

    /// <summary>
    /// 找桌面图标下面那层 WorkerW，壁纸窗口要挂在它里面。
    /// 先按现在的桌面层级找一遍，找到就直接用；只有真没有时才发 0x052C 让系统拆壁纸层 ——
    /// 这条消息会让 explorer 把壁纸层拆了重建，每次切场景都发一遍很容易把 shell 搞挂。
    /// </summary>
    private static IntPtr FindWorkerW()
    {
        // 找到就记着。explorer 没重启时这个句柄一直有效，不必每次切场景都重新枚举 ——
        // 枚举一旦落空就要发 0x052C，那条消息的代价是整个壁纸层被拆了重建。
        if (_workerW != IntPtr.Zero && IsWindow(_workerW)) return _workerW;

        _workerW = IntPtr.Zero;

        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return IntPtr.Zero;

        var existing = LocateWallpaperLayer(progman);
        if (existing != IntPtr.Zero) return _workerW = existing;

        // explorer 刚重启的几秒里 shell 自己还没理顺，这时候让它拆壁纸层就是互相等。
        // 三秒内不重复发，这一次找不到就等下一轮，桌面先黑着也不会把资源管理器弄挂。
        var now = Environment.TickCount64;
        if (now - _lastProbe < 3000) return IntPtr.Zero;
        _lastProbe = now;

        // 0x052C 触发 explorer 拆分 WorkerW 有时存在短暂异步延迟，做最多 5 轮短退避重试。
        int[] retryDelaysMs = [0, 25, 50, 100, 150];
        foreach (var delay in retryDelaysMs)
        {
            if (delay > 0) Thread.Sleep(delay);
            SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0x0002, 400, out _);

            var layer = LocateWallpaperLayer(progman);
            if (layer != IntPtr.Zero) return _workerW = layer;
        }

        // 兜底挂 Progman。实测这条路径画面出不来（Progman 不参与 DWM 合成），
        // 真落到这里说明这台机器的桌面层长得不一样，先留日志别瞎猜。
        RadioLog.Warn("没找到桌面壁纸层 WorkerW，退回挂 Progman，画面可能不显示");
        return _workerW = progman;
    }

    /// <summary>
    /// 按当前桌面层级找壁纸层，纯查询，不惊动 explorer。
    /// SHELLDLL_DefView 在 Progman 下时，排在它后面的那块 WorkerW 就是壁纸层；
    /// 挂在某个顶层窗口下时，那个顶层窗口后面才是 WorkerW。
    /// </summary>
    private static IntPtr LocateWallpaperLayer(IntPtr progman)
    {
        var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView != IntPtr.Zero)
        {
            var sibling = FindWindowEx(progman, defView, "WorkerW", null);
            if (sibling != IntPtr.Zero) return sibling;
        }

        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            var shellView = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (shellView != IntPtr.Zero)
            {
                found = FindWindowEx(IntPtr.Zero, hwnd, "WorkerW", null);
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return found;
    }

    private static (int Left, int Top, int Width, int Height) GetScreenBounds(int index)
    {
        var monitor = Monitors.Of(index);

        return (monitor.Left, monitor.Top, monitor.Width, monitor.Height);
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;

            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = WindowProc,
                hInstance = GetModuleHandle(IntPtr.Zero),
                lpszClassName = ClassName
            };

            RegisterClassEx(ref wc);
            _classRegistered = true;
        }
    }

    /// <summary>
    /// 这窗口只是给 mpv 当画布用，所有消息都尽快打发掉。
    /// 它盖在整块桌面上，只要处理得慢一点，explorer 那边等它就是五秒起步。
    /// </summary>
    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            // 鼠标一律让出去，桌面图标和右键菜单还要用。真正管用的是创建窗口时的
            // WS_EX_TRANSPARENT —— 微软文档写明 HTTRANSPARENT 只在同线程窗口间继续传递。
            case WM_NCHITTEST:
                return new IntPtr(-1);

            // 整屏 2560x1440 的黑底擦除，一次就够卡了，这里直接说"擦过了"。
            case WM_ERASEBKGND:
                return new IntPtr(1);

            // mpv 自己往这块表面提交画面，GDI 这边只要把更新区吃掉，别让它反复来要。
            case WM_PAINT:
                ValidateRect(hwnd, IntPtr.Zero);
                return IntPtr.Zero;

            // 永远不激活，点它当没点。
            case WM_MOUSEACTIVATE:
                return new IntPtr(3);
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsDelegate(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsDelegate callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName,
        int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height,
        uint flags);

    [DllImport("user32.dll")]
    private static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(IntPtr moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax, uint removeMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG message);
}
