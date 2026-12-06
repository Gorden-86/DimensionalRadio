// 桌面频谱窗：无边框透明的小条，贴在桌面上、不进任务栏、不抢焦点。
// 位置可以拖，大小可以拉右下角；拖过之后位置和尺寸都记在 plugins-data 里，
// 下次启动直接回到原地原尺寸。锁定后拖不动、右键不弹、缩放热区清零，
// 但悬停还能看到锁钮点解锁（真穿透鼠标就够不到窗口了）。
// 位置和尺寸的每次落定都写进日志，方便查"它到底跑去哪了"。
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using DimensionalRadio.Plugins;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.Spectrum;

/// <summary>窗口位置和尺寸的记忆。Manual 为真表示用户拖过，不再按设置的初始落点摆。</summary>
internal sealed record SpectrumWindowMemory(double Left, double Top, double Width, double Height, bool Manual);

/// <summary>
/// 一个桌面频谱面板。配置变化调 <see cref="ApplyConfig"/>：样式或几何变了重建视觉树，
/// 窗口大小由用户拖拽决定，内容用 Viewbox 等比缩放适配。采集、跟随、绘制都在 16ms 帧循环里。
/// </summary>
internal sealed class DesktopSpectrumWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;
    private const int WmWindowPosChanging = 0x0046;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);

    /// <summary>内容四周各留一圈呼吸边，胶囊柱的辉光不至于贴着窗口边被切掉。</summary>
    private const double EdgePadding = 4;

    /// <summary>用户能把窗口拖到多小，再小频谱就读不出形了。</summary>
    private const double MinimumWindowWidth = 90;
    private const double MinimumWindowHeight = 36;

    /// <summary>
    /// 窗口顶部留给锁钮的那一行高度（钮 34 + 上下呼吸）。
    /// 无论开没开背景框，窗口永远比频谱内容高出这一条，锁钮才不会压到柱子上。
    /// </summary>
    private const double ButtonZoneHeight = 42;

    /// <summary>
    /// 背景框模式窗口比内容多出来的边（框内衬 5×2 + 描边 1×2）。
    /// 无框模式窗口就是内容本身，不多这一圈。
    /// </summary>
    private const double FrameChrome = 12;

    /// <summary>背景框与桌面歌词卡保持同款视觉：30% 深黑底、1px 白 14% 描边，垫一层不抢内容。</summary>
    private static readonly Brush FrameBackground = new SolidColorBrush(Color.FromArgb(0x4D, 0x0A, 0x0A, 0x0C));
    private static readonly Brush FrameBorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));

    private static readonly string MemoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "spectrum-window.json");

    private const int MaximumRawBandCount = 64;
    private const int MaximumVisualBandCount = MaximumRawBandCount * 2;
    private const double ImmersiveOpacity = 0.58;

    private readonly IPluginContext _context;
    private readonly Func<SpectrumConfig> _readConfig;
    private readonly Action<string, string> _writeSetting;
    private readonly SpectrumBandFollower[] _followers = new SpectrumBandFollower[MaximumVisualBandCount];
    private readonly SpectrumPeakTracker[] _peakTrackers = new SpectrumPeakTracker[MaximumVisualBandCount];
    private readonly float[] _rawLevels = new float[MaximumRawBandCount];
    private readonly float[] _target = new float[MaximumVisualBandCount];
    private readonly float[] _frameLevels = new float[MaximumVisualBandCount];
    private readonly float[] _framePeaks = new float[MaximumVisualBandCount];
    private readonly DispatcherTimer _frame;
    private readonly DispatcherTimer _saveDelay = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private readonly Viewbox _viewbox = new()
    {
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Canvas _canvas = new();

    // 背景框垫在内容底下，框可以整个摘掉（背景/描边/阴影全置空），只剩柱子浮在桌面上。
    private readonly Border _frameBorder = new();

    // 内容和锁按钮叠在同一格 Grid 里：按钮浮在频谱正中，悬停窗口才浮现。
    private readonly Grid _content = new();
    private readonly RowDefinition _topButtonRow = new() { Height = new GridLength(ButtonZoneHeight) };
    private readonly RowDefinition _bottomButtonRow = new() { Height = new GridLength(0) };
    private readonly Border _lockButton;
    private readonly TextBlock _lockIcon = new()
    {
        FontFamily = new FontFamily("Segoe MDL2 Assets"),
        FontSize = 14,
        Foreground = Brushes.White,
        // 图标钉在圆心：TextBlock 默认靠左上画字，不钉就歪。
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center
    };

    private SpectrumVisualSet? _visuals;
    private SpectrumConfig _applied;
    private long _lastFrameTimestamp;
    private bool _dragging;
    private bool _closed;
    private bool _hasManualSize;
    private bool _placed;
    private bool _buttonAtBottom;
    private readonly WindowChrome _chrome;

    public DesktopSpectrumWindow(IPluginContext context, Func<SpectrumConfig> readConfig, Action<string, string> writeSetting)
    {
        _context = context;
        _readConfig = readConfig;
        _writeSetting = writeSetting;
        _applied = readConfig();

        // 无边框透明小条，允许透明就得把背景设成 null，不然 DWM 画一层黑底。
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        AllowsTransparency = true;
        // 底子带一丝 alpha（1/255）：完全透明的像素在分层窗口里会被系统穿透，
        // 鼠标够不着，关掉背景框后锁钮区就是全透明、浮不出来了。
        // 一丝 alpha 肉眼不可见，但 hit-test 有效，整窗矩形都在鼠标范围内。
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ShowActivated = false;
        MinWidth = MinimumWindowWidth;
        MinHeight = MinimumWindowHeight;

        // 无边框窗的边缘拖拽靠 WindowChrome 给出 8 DIP 的缩放热区，别的区域照常鼠标操作。
        // 缩放热区在 native 层生效，WPF 的鼠标事件拦不住，锁定时得把热区宽度一并清零。
        _chrome = new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(8),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        };
        WindowChrome.SetWindowChrome(this, _chrome);

        _lockButton = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(0xBE, 0x20, 0x20, 0x24)),
            BorderBrush = FrameBorderBrush,
            BorderThickness = new Thickness(1),
            Child = _lockIcon,
            Cursor = Cursors.Hand,
            Opacity = 0,
            // 钮区在窗口顶上独立一行，框只包频谱本体——没框的时候钮也不会压到柱子。
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = true
        };
        _lockButton.MouseLeftButtonDown += (_, args) =>
        {
            // 截住别冒泡到窗口，不然点锁也会触发整条拖动。
            args.Handled = true;

            // 点一下切换锁定：写回设置，宿主落盘后会喊 RefreshPanel 按新状态重摆。
            _writeSetting("locked", _applied.Locked ? "false" : "true");
        };
        _lockButton.MouseRightButtonUp += (_, args) =>
        {
            // 锁死之后整窗只剩这颗钮接鼠标，右键菜单也得从这儿进。
            args.Handled = true;
            OpenMenu();
        };

        _viewbox.Child = _canvas;

        // 上行留给锁钮，中间装框（框里才是频谱）；贴屏幕顶时把钮挪到下面一行，
        // 频谱就能贴着桌面顶边，不被一条空白按钮区顶着。关掉背景框只是框空壳。
        _content.RowDefinitions.Add(_topButtonRow);
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _content.RowDefinitions.Add(_bottomButtonRow);
        Grid.SetRow(_lockButton, 0);
        Grid.SetRow(_frameBorder, 1);
        _content.Children.Add(_lockButton);
        _content.Children.Add(_frameBorder);
        _frameBorder.Child = _viewbox;
        Content = _content;

        // 悬停面板才浮现锁钮，鼠标走了就藏；穿透时也藏，靠命中区把鼠标放回来再浮现。
        MouseEnter += (_, _) => _lockButton.Opacity = 1;
        MouseLeave += (_, _) => _lockButton.Opacity = 0;

        // 右键菜单只在没锁的时候从空白弹；锁死之后从锁钮那颗钮进。
        MouseRightButtonUp += (_, _) =>
        {
            if (_applied.Locked) return;
            OpenMenu();
        };

        _frame = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = SpectrumMotion.FrameInterval
        };
        _frame.Tick += (_, _) => AdvanceFrame();

        MouseLeftButtonDown += (_, _) =>
        {
            // 锁定或沉浸式铺底时固定贴边，不触发拖动。
            if (_applied.Locked || _applied.Immersive) return;

            // 拖完才记位置，拖动过程别反复写盘。
            try
            {
                _dragging = true;
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标按键已释放时 DragMove 会抛，忽略即可。
            }
            finally
            {
                _dragging = false;
                Remember();
            }
        };

        // 拉完边缘松手时 WindowChrome 不给回调，用尺寸变化兜一下：稳定下来的尺寸记进记忆和日志。
        SizeChanged += (_, _) =>
        {
            if (_dragging || _applied.Locked || _applied.Immersive) return;

            _hasManualSize = true;
            _saveDelay.Stop();
            _saveDelay.Start();
        };
        _saveDelay.Tick += (_, _) =>
        {
            _saveDelay.Stop();
            Remember();
        };

        PlaceInitial();

        Loaded += (_, _) =>
        {
            ApplyConfig(_applied);
            _frame.Start();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _frame.Start();
            else _frame.Stop();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 工具窗口 + 不激活：不占任务栏，点了也不会把主程序抢到前台。
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        SetWindowLong(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);

        // 点击穿透只放过锁钮，频谱柱体、背景和空白都按 HTTRANSPARENT 落到桌面。
        PanelClickThrough.Attach(this, IsLockButton, () => ClickThroughActive);

        // 沉浸式铺底或固定于桌面永远沉在最底层，绝不遮挡工作窗口。
        HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        if (_applied.Immersive || _applied.PinToDesktop) SendToBottom();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmWindowPosChanging && (_applied.Immersive || _applied.PinToDesktop) && lParam != IntPtr.Zero)
        {
            var pos = Marshal.PtrToStructure<WindowPos>(lParam);
            pos.HwndInsertAfter = HwndBottom;
            pos.Flags = (pos.Flags & ~SwpNoZOrder) | SwpNoActivate;
            Marshal.StructureToPtr(pos, lParam, false);
        }

        return IntPtr.Zero;
    }

    private void SendToBottom()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        SetWindowPos(handle, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    // —— 宿主窗口注册表：Title 直接用 Window.Title；锁定状态和位置尺寸实时读；
    //    下发指令走写回链（写 locked 设置键），通报和落盘都在宿主那条链上完成。 ——
    public bool Locked => _applied.Locked;

    public PanelBounds Bounds => new(Left, Top, Width, Height);

    public void SetLocked(bool locked) => _writeSetting("locked", locked ? "true" : "false");

    /// <summary>按新配置重摆面板。样式或几何变了就重建视觉树，只是颜色变了就换画刷。</summary>
    public void ApplyConfig(SpectrumConfig config)
    {
        if (_closed) return;

        var immersiveChanged = _applied.Immersive != config.Immersive;
        var pinChanged = _applied.PinToDesktop != config.PinToDesktop;
        var needsRebuild = _visuals is null ||
            immersiveChanged ||
            _applied.Style != config.Style ||
            _applied.Bands != config.Bands ||
            Math.Abs(_applied.HeightDip - config.HeightDip) > 0.01 ||
            _applied.SensitivityPercent != config.SensitivityPercent ||
            _applied.ShowPeakMarkers != config.ShowPeakMarkers ||
            _applied.ShowFrame != config.ShowFrame;
        var needsRecolor = !needsRebuild && _applied.Foreground != config.Foreground;
        var anchorMoved = _applied.Anchor != config.Anchor;

        if (needsRebuild)
        {
            RebuildVisuals(config);
        }
        else if (needsRecolor)
        {
            _visuals?.ApplyForeground(new SolidColorBrush(config.Foreground), Theme(config));
        }

        if (config.Immersive)
        {
            ApplyImmersiveBounds(config);
            ApplyImmersiveVisualEffect(config);
        }
        else
        {
            if (immersiveChanged)
            {
                _viewbox.Opacity = 1;
                _viewbox.OpacityMask = null;
                RestoreNormalBounds(config);
            }
            else if (needsRebuild && !_hasManualSize)
            {
                Width = _canvas.Width + FrameChromeOf(config);
                Height = _canvas.Height + ButtonZoneHeight + FrameChromeOf(config);
            }

            if (!_placed || anchorMoved) Place(config);
        }

        // 锁定或沉浸式铺底时禁用边缘缩放热区。
        var lockResize = config.Locked || config.Immersive;
        ResizeMode = lockResize ? ResizeMode.NoResize : ResizeMode.CanResize;
        _chrome.ResizeBorderThickness = lockResize ? new Thickness(0) : new Thickness(8);
        if (_applied.Locked != config.Locked)
        {
            RadioLogs.Info($"位置{(config.Locked ? "已锁定" : "已解锁")}：{DescribeBounds()}");
        }

        _lockIcon.Text = config.Locked ? "\uE785" : "\uE72E";
        _applied = config;
        Topmost = !config.Immersive && !config.PinToDesktop;
        if ((immersiveChanged || pinChanged) && (config.Immersive || config.PinToDesktop))
            SendToBottom();

        UpdateButtonEdge();
        ApplyClickThrough();
    }

    private bool EffectiveShowFrame => _applied.ShowFrame && !_applied.Immersive;

    /// <summary>锁定后、无背景框（或沉浸式铺底）时点空白才透下去；没锁的时候还要拖、要调，别把鼠标抢走。</summary>
    private bool ClickThroughActive => _applied.ClickThrough && !EffectiveShowFrame && _applied.Locked;

    private void ApplyImmersiveBounds(SpectrumConfig config)
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left;
        Width = area.Width;
        Height = _canvas.Height + ButtonZoneHeight;
        Top = config.Anchor == SpectrumAnchor.TopCenter
            ? area.Top
            : area.Bottom - Height;
        _placed = true;
        SendToBottom();
    }

    private void ApplyImmersiveVisualEffect(SpectrumConfig config)
    {
        // 贴底时底部实色向上渐隐，贴顶时顶部实色向下渐隐，保持柔和氛围不抢窗口重心。
        var mask = new LinearGradientBrush
        {
            StartPoint = config.Anchor == SpectrumAnchor.TopCenter ? new Point(0, 0) : new Point(0, 1),
            EndPoint = config.Anchor == SpectrumAnchor.TopCenter ? new Point(0, 1) : new Point(0, 0)
        };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF), 0.45));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1));
        mask.Freeze();
        _viewbox.Opacity = ImmersiveOpacity;
        _viewbox.OpacityMask = mask;
    }

    private void RestoreNormalBounds(SpectrumConfig config)
    {
        var memory = ReadMemory();
        if (memory is { Manual: true })
        {
            Left = memory.Left;
            Top = memory.Top;
            if (memory.Width > 0 && memory.Height > 0)
            {
                Width = memory.Width;
                Height = memory.Height;
                _hasManualSize = true;
            }
            else
            {
                Width = _canvas.Width + FrameChromeOf(config);
                Height = _canvas.Height + ButtonZoneHeight + FrameChromeOf(config);
                _hasManualSize = false;
            }

            _placed = true;
            return;
        }

        _hasManualSize = false;
        Width = _canvas.Width + FrameChromeOf(config);
        Height = _canvas.Height + ButtonZoneHeight + FrameChromeOf(config);
        Place(config);
    }

    /// <summary>锁钮这一行在窗口内侧还是贴屏幕顶时挪到下面，让频谱本体能压到顶边。</summary>
    private void UpdateButtonEdge()
    {
        var area = SystemParameters.WorkArea;
        var roomAbove = Math.Max(0, Top - area.Top);
        var roomBelow = Math.Max(0, area.Bottom - (Top + Height));
        var bottom = roomAbove < ButtonZoneHeight && roomBelow > roomAbove;

        if (bottom == _buttonAtBottom) return;

        _buttonAtBottom = bottom;
        _topButtonRow.Height = new GridLength(bottom ? 0 : ButtonZoneHeight);
        _bottomButtonRow.Height = new GridLength(bottom ? ButtonZoneHeight : 0);
        Grid.SetRow(_lockButton, bottom ? 2 : 0);
    }

    /// <summary>穿透时频谱整块不接鼠标，只留锁钮；锁钮平时淡出，命中区保留，鼠标移上去再浮现。</summary>
    private void ApplyClickThrough()
    {
        var through = ClickThroughActive;
        _viewbox.IsHitTestVisible = !through;
        _frameBorder.IsHitTestVisible = !through;
        _lockButton.IsHitTestVisible = true;
        _lockButton.Opacity = IsMouseOver ? 1 : 0;
    }

    private bool IsLockButton(Point local)
    {
        // 钮可以淡出，但命中区不能跟着消失：穿透时全靠这一小块把鼠标放回来，
        // 鼠标移进来才让钮浮现，不然锁死以后就再也点不到解锁了。
        var origin = _lockButton.TranslatePoint(new Point(0, 0), this);
        return new Rect(origin, _lockButton.RenderSize).Contains(local);
    }

    /// <summary>右键菜单入口：没锁时从鼠标位置弹，锁死时从锁钮弹，菜单里能关掉点击穿透。</summary>
    private void OpenMenu()
    {
        var config = _applied;
        var menu = new ContextMenu();

        var immersive = new MenuItem
        {
            Header = config.Immersive ? "关闭沉浸式铺底" : "开启沉浸式铺底"
        };
        immersive.Click += (_, _) => _writeSetting("immersive", config.Immersive ? "false" : "true");
        menu.Items.Add(immersive);

        var clickThrough = new MenuItem
        {
            Header = config.ClickThrough ? "关闭点击穿透" : "开启点击穿透"
        };
        clickThrough.Click += (_, _) => _writeSetting("clickThrough", config.ClickThrough ? "false" : "true");
        menu.Items.Add(clickThrough);

        if (!config.Immersive)
        {
            var frame = new MenuItem
            {
                Header = config.ShowFrame ? "关闭背景框" : "开启背景框"
            };
            frame.Click += (_, _) => _writeSetting("showFrame", config.ShowFrame ? "false" : "true");
            menu.Items.Add(frame);
        }

        menu.Items.Add(new Separator());

        var exit = new MenuItem { Header = "退出" };
        exit.Click += (_, _) => _writeSetting("enabled", "false");
        menu.Items.Add(exit);

        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>沉浸式横跨全屏，原始频段加倍（32–64），镜像后 64–128 根，屏幕再宽也不显稀疏。</summary>
    private static int ResolveRawBands(SpectrumConfig config) =>
        config.Immersive ? Math.Clamp(config.Bands * 2, 32, MaximumRawBandCount) : Math.Min(config.Bands, MaximumRawBandCount);

    /// <summary>重建频谱视觉树和内容逻辑尺寸；沉浸式铺底按整屏宽镜像展开。</summary>
    private void RebuildVisuals(SpectrumConfig config)
    {
        _visuals?.Clear();
        _canvas.Children.Clear();

        var rawBands = ResolveRawBands(config);
        var visualBands = config.Immersive ? rawBands * 2 : rawBands;
        double? spanWidth = config.Immersive ? Math.Max(200, SystemParameters.WorkArea.Width) : null;
        _canvas.Width = spanWidth ?? (SpectrumGeometry.CalculateContentWidthDip(visualBands) + EdgePadding * 2);
        _canvas.Height = config.HeightDip + (config.Immersive ? 0 : EdgePadding * 2);
        ApplyFrame(config.ShowFrame && !config.Immersive);
        _visuals = new SpectrumVisualSet(
            _canvas, config.Style, visualBands, config.HeightDip,
            new SolidColorBrush(config.Foreground), Theme(config), config.SensitivityPercent,
            config.ShowPeakMarkers, spanWidth);
        _visuals.Clear();
    }

    /// <summary>有框模式下窗口比内容多出来的那一圈。</summary>
    private static double FrameChromeOf(SpectrumConfig config) => config.ShowFrame && !config.Immersive ? FrameChrome : 0;

    /// <summary>背景框的开与关。参数照桌面歌词卡：半透明深黑底、细白描边、一点下坠阴影。</summary>
    private void ApplyFrame(bool showFrame)
    {
        if (showFrame)
        {
            _frameBorder.Background = FrameBackground;
            _frameBorder.BorderBrush = FrameBorderBrush;
            _frameBorder.BorderThickness = new Thickness(1);
            _frameBorder.Padding = new Thickness(5);
            _frameBorder.CornerRadius = new CornerRadius(10);
            _frameBorder.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 28,
                ShadowDepth = 6,
                Direction = 270,
                Opacity = 0.3,
                Color = Colors.Black
            };
        }
        else
        {
            _frameBorder.Background = null;
            _frameBorder.BorderBrush = null;
            _frameBorder.BorderThickness = new Thickness(0);
            _frameBorder.Padding = new Thickness(0);
            _frameBorder.Effect = null;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _frame.Stop();
        _saveDelay.Stop();
        Remember();
        base.OnClosed(e);
    }

    /// <summary>还没拖过时才按设置的落点摆；拖过的位置和尺寸用户说了算。</summary>
    private void PlaceInitial()
    {
        RebuildVisuals(_applied);

        var memory = ReadMemory();
        if (memory is { Manual: true })
        {
            Left = memory.Left;
            Top = memory.Top;

            // 旧版记忆文件只存过位置，尺寸用内容逻辑尺寸补上。
            if (memory.Width > 0 && memory.Height > 0)
            {
                Width = memory.Width;
                Height = memory.Height;
                _hasManualSize = true;
            }
            else
            {
                Width = _canvas.Width + FrameChromeOf(_applied);
                Height = _canvas.Height + ButtonZoneHeight + FrameChromeOf(_applied);
            }

            _placed = true;
            RadioLogs.Info($"启动恢复记忆位置：{DescribeBounds()}");
            return;
        }

        Width = _canvas.Width + FrameChromeOf(_applied);
        Height = _canvas.Height + ButtonZoneHeight + FrameChromeOf(_applied);
        Place(_applied);
    }

    /// <summary>按当前设置落位：有记忆用记忆，没有按锚点居中。</summary>
    private void Place(SpectrumConfig config)
    {
        var memory = ReadMemory();
        if (memory is { Manual: true })
        {
            Left = memory.Left;
            Top = memory.Top;
            _placed = true;
            return;
        }

        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = config.Anchor == SpectrumAnchor.TopCenter
            ? area.Top + 14
            : area.Bottom - Height - 14;
        _placed = true;
        RadioLogs.Info($"按设置摆位（{AnchorLabel(config.Anchor)}）：{DescribeBounds()}");
    }

    private static SpectrumVisualTheme Theme(SpectrumConfig config) => new(
        UseMasks: true,
        ShowPeakMarkers: config.ShowPeakMarkers,
        BarBaseOpacity: 0.55,
        DotOpacity: 0.85,
        UnlitPixelOpacity: SpectrumGeometry.UnlitPixelOpacity);

    /// <summary>
    /// 帧循环：读电平 → 跟随器推进 → 画。柱状图的柱高交给合成线程动画，
    /// 这边只按帧推峰值帽，其它样式整帧重画。
    /// </summary>
    private void AdvanceFrame()
    {
        if (_visuals is null) return;

        var config = _applied;
        var rawCount = ResolveRawBands(config);

        _context.ReadAudioSpectrum(_rawLevels.AsSpan(0, rawCount));

        var count = config.Immersive ? rawCount * 2 : rawCount;
        if (config.Immersive)
        {
            // 左右镜像对称：低频落在两端，高频聚在正中。
            for (var index = 0; index < rawCount; index++)
            {
                _target[index] = _rawLevels[index];
                _target[count - 1 - index] = _rawLevels[index];
            }
        }
        else
        {
            _rawLevels.AsSpan(0, rawCount).CopyTo(_target);
        }

        var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsed = _lastFrameTimestamp == 0
            ? SpectrumMotion.FrameInterval
            : System.Diagnostics.Stopwatch.GetElapsedTime(_lastFrameTimestamp, timestamp);
        _lastFrameTimestamp = timestamp;
        if (elapsed > SpectrumMotion.MaximumFrameElapsed) elapsed = SpectrumMotion.MaximumFrameElapsed;

        var isBarStyle = config.Style is SpectrumStyle.Bars or SpectrumStyle.MirroredBars;
        if (isBarStyle)
        {
            _visuals.ApplyLevels(_target.AsSpan(0, count), animate: true, SpectrumMotion.FastDuration);
            for (var index = 0; index < count; index++)
                _peakTrackers[index].Observe(_target[index]);
        }
        else
        {
            var settled = true;
            for (var index = 0; index < count; index++)
            {
                _followers[index].Advance(_target[index], elapsed, SpectrumMotion.FastDuration);
                _frameLevels[index] = _followers[index].Level;
                _framePeaks[index] = _followers[index].Peak;
                if (!_followers[index].IsSettled(_target[index])) settled = false;
            }

            _visuals.ApplyLevels(_frameLevels.AsSpan(0, count), animate: false);
            _visuals.ApplyPeaks(_framePeaks.AsSpan(0, count));

            // 全部落定就停帧循环，安静的歌不让计时器空转。
            if (settled && AllSilent(_target.AsSpan(0, count))) return;
        }

        if (isBarStyle)
        {
            for (var index = 0; index < count; index++)
                _framePeaks[index] = _peakTrackers[index].Peak;
            _visuals.ApplyPeaks(_framePeaks.AsSpan(0, count));
        }
    }

    private static bool AllSilent(ReadOnlySpan<float> levels)
    {
        foreach (var level in levels)
            if (level > 0.001f)
                return false;

        return true;
    }

    private void Remember()
    {
        if (_dragging || _applied.Immersive) return;

        UpdateButtonEdge();
        SaveMemory();
        RadioLogs.Info($"位置已记住：{DescribeBounds()}");
    }

    private void SaveMemory()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
            var memory = new SpectrumWindowMemory(Left, Top, Width, Height, Manual: true);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(memory));
        }
        catch (Exception exception)
        {
            RadioLogs.Warn("保存频谱窗口位置失败", exception);
        }
    }

    private static SpectrumWindowMemory? ReadMemory()
    {
        try
        {
            if (!File.Exists(MemoryPath)) return null;
            return JsonSerializer.Deserialize<SpectrumWindowMemory>(File.ReadAllText(MemoryPath));
        }
        catch (Exception exception)
        {
            RadioLogs.Warn("读取频谱窗口位置失败", exception);
            return null;
        }
    }

    private static string AnchorLabel(SpectrumAnchor anchor) =>
        anchor == SpectrumAnchor.TopCenter ? "顶部居中" : "底部居中";

    /// <summary>当前窗口的落点，日志和记忆共用。</summary>
    private string DescribeBounds() =>
        $"({Left:0}，{Top:0})，大小 {Width:0}×{Height:0}";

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

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter,
        int x, int y, int cx, int cy, uint flags);
}


