// 辉光管时钟窗：无边框透明，贴在桌面上、不进任务栏、不抢焦点，可拖动、位置有记忆。
// 每颗管就是一张真管照片，数字变了换图并淡入；计时 200ms 对表，数字没变就不动。
// 位置记忆落在 plugins-data 里，跟桌面频谱一个待遇。
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.NixieClock;

/// <summary>窗口位置记忆。Manual 为真表示用户拖过，不再按默认落点摆。</summary>
internal sealed record NixieWindowMemory(double Left, double Top, bool Manual);

/// <summary>当前生效的一组显示配置。</summary>
internal sealed record NixieConfig(
    bool Topmost, bool PinToDesktop, bool ShowSeconds, bool Use24Hour, double TubeHeight, bool ShowBackground,
    bool DivergenceMode, int DivergenceOdds, int OtherOdds, bool Locked, bool ClickThrough);

/// <summary>世界线探测器状态：上次检测时刻、当前变动率、命中收束期、音效档位。持久化跨重启。</summary>
internal sealed record DivergenceState(
    DateTime? LastDetect, int Value, DateTime? SteinsGateUntil, DateTime? ShakeUntil, string Sound);

/// <summary>一条世界线到达记录：什么时候测到的，测到了哪条。</summary>
internal sealed record ArrivalRecord(DateTime Time, int Value, string Name);

/// <summary>
/// 桌面辉光管时钟。管子全是 Asterecho/Nixie 的真管照片，黑底已在加载时键控成透明。
/// 配置变化调 <see cref="ApplyConfig"/>：管数或尺寸变了重建管行，其余改窗口属性。
/// </summary>
internal sealed class NixieClockWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    private static readonly string MemoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "nixie-clock.json");

    private static readonly string DivergencePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "nixie-clock-divergence.json");

    private static readonly string ArrivalLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "nixie-clock-divergence-log.json");

    /// <summary>已知世界线表（整数存储，六位小数），按变动率排；检测值对上哪条就记一次到达。</summary>
    private static readonly (int Value, string Name)[] KnownLines =
    [
        (0, "α · 初始参照世界线"),
        (456903, "α · Luka性别改变相关分支"),
        (523299, "α · IBN 5100相关分支"),
        (571015, "α · Lotto 6 D-Mail 分支"),
        (571024, "α · 本篇序章世界线"),
        (SteinsGateValue, "Steins Gate · 命运石之门"),
        (1123581, "β · Fibonacci World Line"),
        (1130205, "β · 经典β世界线分支"),
        (1130426, "β · 本篇初始相关世界线"),
        (2615074, "γ · 暗黑次元的海德"),
    ];

    /// <summary>LOG 的序列化选项：缩进加不转义中文，记事本打开就能看。</summary>
    private static readonly JsonSerializerOptions LogJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>世界线检测周期，按真实时间差算，不靠计时器累计。</summary>
    private static readonly TimeSpan DetectInterval = TimeSpan.FromMinutes(15);

    /// <summary>命运石之门世界线：1.048596（整数存储，六位小数）。</summary>
    private const int SteinsGateValue = 1048596;

    /// <summary>变动率上限 2.999999（整数存储）。</summary>
    private const int DivergenceMax = 2999999;

    /// <summary>窗口顶部留给锁钮的那一行高度（钮 34 + 上下呼吸），照频谱的做法，钮不压管子。</summary>
    private const double ButtonZoneHeight = 42;

    private readonly Grid _root = new();
    private readonly RowDefinition _topButtonRow = new() { Height = new GridLength(ButtonZoneHeight) };
    private readonly RowDefinition _bottomButtonRow = new() { Height = new GridLength(0) };
    private readonly StackPanel _lane = new() { Orientation = Orientation.Horizontal };
    private readonly Border _frame = new();
    private readonly TextBlock _captionTitle = new()
    {
        Text = "STEINS GATE",
        Foreground = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x48))),
        HorizontalAlignment = HorizontalAlignment.Center,
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _captionSub = new()
    {
        Text = "El psy congroo.",
        Foreground = Freeze(new SolidColorBrush(Color.FromRgb(0xC8, 0x88, 0x40))),
        HorizontalAlignment = HorizontalAlignment.Center,
        Visibility = Visibility.Collapsed
    };
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(200)
    };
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
    private readonly Border _lockButton;

    private NixieConfig _applied;
    private Image[] _tubes = [];
    private readonly int[] _shown = [-1, -1, -1, -1, -1, -1, -1];
    private readonly Action<string, string> _writeSetting;
    private readonly Random _rng = new();
    private DivergenceState _divergence = LoadDivergence();
    private bool _placed;
    private bool _closed;
    private bool _buttonAtBottom;

    public NixieClockWindow(Func<NixieConfig> readConfig, Action<string, string> writeSetting)
    {
        _writeSetting = writeSetting;
        _applied = readConfig();

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        // 窗口尺寸不自动量：SizeToContent 在行尾有裁切的老毛病，8 根管少一根整个时间就残了，
        // 管行建完后手动把宽高算死。
        SizeToContent = SizeToContent.Manual;
        // 底子带一丝 alpha：全透明像素在分层窗口里会被系统穿透，鼠标够不着窗口。
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ShowActivated = false;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        _frame.Child = _lane;

        // 位置锁钮照频谱同款：悬停面板才浮现，点一下切换锁定，锁了就拖不动也点不出菜单。
        _lockButton = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = Freeze(new SolidColorBrush(Color.FromArgb(0xBE, 0x20, 0x20, 0x24))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))),
            BorderThickness = new Thickness(1),
            Child = _lockIcon,
            Cursor = Cursors.Hand,
            Opacity = 0,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _lockButton.MouseLeftButtonDown += (_, args) =>
        {
            // 截住别冒泡到窗口，不然点锁会触发拖动和双击切模式。
            args.Handled = true;
            _writeSetting("locked", _applied.Locked ? "false" : "true");
        };
        _lockButton.MouseRightButtonUp += (_, args) =>
        {
            // 锁死后整窗只剩这颗钮接鼠标，右键菜单也得从这里进。
            args.Handled = true;
            OpenMenu();
        };
        _lockIcon.Text = _applied.Locked ? "\uE785" : "\uE72E";
        Grid.SetRow(_lockButton, 0);
        _root.Children.Add(_lockButton);
        // 彩蛋字幕分两处：STEINS GATE 在管子上方，El psy congroo. 在管子下面，
        // 都是命中期才现身，平时收起来不占地方。BONX 是 Medium 字重，显式请求 Medium。
        _captionTitle.FontFamily = LoadBonxFont();
        _captionSub.FontFamily = LoadBonxFont();
        _captionTitle.FontWeight = FontWeights.Medium;
        _captionSub.FontWeight = FontWeights.Medium;
        _captionTitle.FontSize = _applied.TubeHeight * 0.30;
        _captionSub.FontSize = _applied.TubeHeight * 0.16;
        _captionTitle.Margin = new Thickness(0, 4, 0, 2);
        _captionSub.Margin = new Thickness(0, 4, 0, 0);
        // 行序：钮行在上、字幕、管行、字幕，尾部再留一格给贴顶时挪下来的锁钮。
        _root.RowDefinitions.Add(_topButtonRow);
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(_bottomButtonRow);
        Grid.SetRow(_captionTitle, 1);
        Grid.SetRow(_frame, 2);
        Grid.SetRow(_captionSub, 3);
        _root.Children.Add(_captionTitle);
        _root.Children.Add(_frame);
        _root.Children.Add(_captionSub);
        Content = _root;

        // 按住就能拖，松手记住落点；双击切换世界线探测器（彩蛋入口就这一个，不在菜单里露脸）。
        MouseLeftButtonDown += (_, e) =>
        {
            // 锁定就是一块死面板：拖动和双击切模式都停，解锁靠悬停出现的锁钮。
            if (_applied.Locked) return;

            if (e.ClickCount == 2)
            {
                _writeSetting("divergence-mode", _applied.DivergenceMode ? "false" : "true");
                return;
            }
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标按键已释放时 DragMove 会抛，忽略即可。
            }
            finally
            {
                Remember();
            }
        };

        // 悬停面板才浮现锁钮，鼠标走了就藏；锁定和穿透下也一样，不拿常亮当解锁提示。
        MouseEnter += (_, _) => _lockButton.Opacity = 1;
        MouseLeave += (_, _) => _lockButton.Opacity = 0;

        // 右键菜单：普通时钟一套设置，探测器模式一套彩蛋菜单，模式不分家就乱套了。
        // 锁定时整窗只剩锁钮接鼠标，菜单从锁钮那边进；没锁就按鼠标位置弹。
        MouseRightButtonUp += (_, _) =>
        {
            if (_applied.Locked) return;
            OpenMenu();
        };

        _tick.Tick += (_, _) => UpdateTime();

        Loaded += (_, _) => _tick.Start();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _tick.Start();
            else _tick.Stop();
        };

        ApplyConfig(_applied);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 工具窗口 + 不激活：不占任务栏，点了也不会把主程序抢到前台。
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GwlExStyle,
            GetWindowLong(handle, GwlExStyle) | WsExToolWindow | WsExNoActivate);
        _applyDesktopPin = PanelDesktopPin.Attach(this, () => _applied.PinToDesktop);

        // 穿透时只放过锁钮，管子、字幕和空白都交给桌面。钮的亮灭跟着命中区走，
        // 指针压到那块 34×34 上就浮现、点击接回来，移开就灭。
        PanelClickThrough.Attach(this, IsLockButton, () => ClickThroughActive,
            over => _lockButton.Opacity = over ? 1 : 0);
    }

    // —— 宿主窗口注册表：Title 直接用 Window.Title；锁定状态和位置尺寸实时读；
    //    下发指令走写回链（写 locked 设置键），通报和落盘都在宿主那条链上完成。 ——
    public bool Locked => _applied.Locked;

    public PanelBounds Bounds => new(Left, Top, Width, Height);

    public void SetLocked(bool locked) => _writeSetting("locked", locked ? "true" : "false");

    /// <summary>按新配置重摆：模式、管数或尺寸变了重建管行，其余改窗口属性。</summary>
    public void ApplyConfig(NixieConfig config)
    {
        if (_closed) return;

        var structureChanged = _tubes.Length != TubeCount(config) ||
            Math.Abs(_applied.TubeHeight - config.TubeHeight) > 0.01 ||
            _applied.DivergenceMode != config.DivergenceMode;

        Topmost = !config.PinToDesktop && config.Topmost;

        // 模式刚打开、或几率刚调整：清掉上次检测时刻，下个心跳立刻重检，改完就能看到效果。
        if (config.DivergenceOdds != _applied.DivergenceOdds ||
            config.OtherOdds != _applied.OtherOdds ||
            (config.DivergenceMode && !_applied.DivergenceMode))
        {
            _divergence = _divergence with { LastDetect = null };
        }

        // 先换配置再重摆：RebuildLane 尾部的对表按新配置分流，顺序反了会用旧模式算新管子。
        _applied = config;
        _applyDesktopPin?.Invoke();

        if (structureChanged) RebuildLane(config);

        // 离开彩蛋模式把命中期演出清干净：辉光、两行字幕，别让残影跟着时钟走。
        if (!config.DivergenceMode)
        {
            ApplySteinsAmbience(false);
            ShowCaption(false);
        }

        ApplyFrame(config.ShowBackground, config.TubeHeight);

        // 锁钮图标跟着锁定状态换，显隐归悬停和穿透轮询管，这里不动它。
        _lockIcon.Text = config.Locked ? "\uE785" : "\uE72E";

        if (!_placed) Place();

        UpdateButtonEdge();
        ApplyClickThrough();
    }

    /// <summary>锁定后、没底框时点空白才透下去；没锁的时候还要拖、要调，别把鼠标抢走。</summary>
    private bool ClickThroughActive => _applied.ClickThrough && !_applied.ShowBackground && _applied.Locked;

    /// <summary>贴屏幕顶时锁钮挪到下沿，管子才能顶到桌面边；离开顶部再放回上沿。</summary>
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
        Grid.SetRow(_lockButton, bottom ? 4 : 0);
    }

    /// <summary>穿透时管子整块不接鼠标，只留锁钮；钮的显隐交给轮询，跟着命中区亮灭。</summary>
    private void ApplyClickThrough()
    {
        var through = ClickThroughActive;
        _frame.IsHitTestVisible = !through;
        _lane.IsHitTestVisible = !through;
        _captionTitle.IsHitTestVisible = !through;
        _captionSub.IsHitTestVisible = !through;
        _lockButton.IsHitTestVisible = true;

        // 穿透期间显隐全归 PanelClickThrough 的 20ms 轮询，这里只在没穿透时按窗口悬停定；
        // 进穿透先不拍，下一拍轮询就把钮收掉，鼠标压到命中区再亮。
        if (!through) _lockButton.Opacity = IsMouseOver ? 1 : 0;
    }

    private bool IsLockButton(Point local)
    {
        // 钮淡出了，命中区也得留着：穿透时全靠这一小块把鼠标放回来，不然锁死就解不开。
        var origin = _lockButton.TranslatePoint(new Point(0, 0), this);
        return new Rect(origin, _lockButton.RenderSize).Contains(local);
    }

    /// <summary>底框：仪器面板的暗底加细描边；关掉就只剩管子悬浮在桌面上。</summary>
    private void ApplyFrame(bool show, double tubeHeight)
    {
        _frame.Padding = new Thickness(tubeHeight * 0.18);
        _frame.Margin = new Thickness(show ? 4 : 0);
        _frame.CornerRadius = new CornerRadius(show ? 14 : 0);

        if (show)
        {
            _frame.Background = Freeze(new SolidColorBrush(Color.FromArgb(0xB4, 0x10, 0x0D, 0x0A)));
            _frame.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x3C, 0xC8, 0xA8, 0x78)));
            _frame.BorderThickness = new Thickness(1);
        }
        else
        {
            _frame.Background = null;
            _frame.BorderBrush = null;
            _frame.BorderThickness = new Thickness(0);
        }
    }

    private static int TubeCount(NixieConfig config) =>
        config.DivergenceMode ? 7 : config.ShowSeconds ? 6 : 4;

    /// <summary>
    /// 重建管行：时钟模式时组·分组·[秒组]，探测器模式整数位·小数六位。
    /// 间距分两档：数字之间收紧，分隔点两侧撑开——把整串读成三组，
    /// 分不开就会被人读成 0.41.22 这种小数。
    /// </summary>
    private void RebuildLane(NixieConfig config)
    {
        _lane.Children.Clear();
        _shown.AsSpan().Fill(-1);

        var height = config.TubeHeight;
        var width = height * NixieTubeAssets.AspectRatio;
        var innerGap = height * 0.04;
        var groupGap = height * 0.12;

        Image MakeDigit()
        {
            var tube = new Image
            {
                Source = NixieTubeAssets.Digit(0),
                Width = width,
                Height = height,
                Opacity = 0.08,
                Margin = new Thickness(0, 0, innerGap, 0)
            };
            RenderOptions.SetBitmapScalingMode(tube, BitmapScalingMode.HighQuality);
            return tube;
        }

        Image MakeSeparator()
        {
            var tube = new Image
            {
                Source = NixieTubeAssets.Colon,
                Width = width,
                Height = height,
                Margin = new Thickness(groupGap, 0, groupGap, 0)
            };
            RenderOptions.SetBitmapScalingMode(tube, BitmapScalingMode.HighQuality);
            return tube;
        }

        // 顺序：时钟是 时十 时个 分隔 分十 分个 [分隔 秒十 秒个]；探测器是 整数位 分隔 小数六位。
        var digits = new List<Image>();

        void AddDigit()
        {
            var tube = MakeDigit();
            _lane.Children.Add(tube);
            digits.Add(tube);
        }

        if (config.DivergenceMode)
        {
            AddDigit();
            _lane.Children.Add(MakeSeparator());
            AddDigit();
            AddDigit();
            AddDigit();
            AddDigit();
            AddDigit();
            AddDigit();
        }
        else
        {
            AddDigit();
            AddDigit();
            _lane.Children.Add(MakeSeparator());
            AddDigit();
            AddDigit();
            if (config.ShowSeconds)
            {
                _lane.Children.Add(MakeSeparator());
                AddDigit();
                AddDigit();
            }
        }

        // 尾管不带右边距；窗口宽高逐管累加（管宽 + 左右边距 + 底框留白）算死，一根都裁不掉。
        var last = (FrameworkElement)_lane.Children[^1];
        last.Margin = new Thickness(last.Margin.Left, 0, 0, 0);

        var framePad = height * 0.18;
        var frameMargin = config.ShowBackground ? 8 : 0;
        var laneWidth = _lane.Children.OfType<FrameworkElement>()
            .Sum(item => item.Width + item.Margin.Left + item.Margin.Right);
        Width = laneWidth + framePad * 2 + 2 + frameMargin;

        _captionTitle.FontSize = height * 0.30;
        _captionSub.FontSize = height * 0.16;
        UpdateWindowHeight(false);

        _tubes = [.. digits];

        UpdateTime(force: true);
    }

    /// <summary>窗口高度：顶部锁钮行、管行加底框留白，彩蛋字幕现身时再加一行字高。</summary>
    private void UpdateWindowHeight(bool withCaption)
    {
        var height = _applied.TubeHeight;
        var framePad = height * 0.18;
        var frameMargin = _applied.ShowBackground ? 8 : 0;
        // 命中期上下各挂一行字幕，高度多留 0.75 倍管高。
        Height = ButtonZoneHeight + height + framePad * 2 + 2 + frameMargin + (withCaption ? height * 0.75 : 0);
    }

    /// <summary>换管：负数是熄灭管，压到刚能看见轮廓；正常数字换图加 100ms 淡入。</summary>
    private void SetTube(Image tube, int digit)
    {
        if (digit < 0)
        {
            tube.BeginAnimation(OpacityProperty, null);
            tube.Source = NixieTubeAssets.Unlit;
            tube.Opacity = 0.08;
            return;
        }

        tube.Source = NixieTubeAssets.Digit(digit);
        // 换图瞬间从暗淡起，模拟灯丝重新点亮。
        tube.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(100)));
    }

    /// <summary>对表入口：探测器模式走世界线，时钟模式照常对表。</summary>
    private void UpdateTime(bool force = false)
    {
        if (_applied.DivergenceMode)
        {
            UpdateDivergence();
            return;
        }

        var config = _applied;
        var now = DateTime.Now;
        var hour = config.Use24Hour ? now.Hour : (now.Hour % 12 is 0 ? 12 : now.Hour % 12);
        // 24 小时制前导零照常点亮（00 点），12 小时制十位才留空当死管。
        var hourTens = config.Use24Hour ? hour / 10 : (hour >= 10 ? 1 : -1);

        int[] digits = config.ShowSeconds
            ? [hourTens, hour % 10, now.Minute / 10, now.Minute % 10, now.Second / 10, now.Second % 10]
            : [hourTens, hour % 10, now.Minute / 10, now.Minute % 10];

        if (force) _shown.AsSpan().Fill(-1);

        for (var index = 0; index < _tubes.Length; index++)
        {
            // 管子比位数多就熄掉，模式切换瞬间不留上一副牌面的残影。
            var digit = index < digits.Length ? digits[index] : -1;
            if (digit == _shown[index]) continue;

            _shown[index] = digit;
            SetTube(_tubes[index], digit);
        }
    }

    /// <summary>
    /// 世界线探测器：每 15 分钟按真实时间差检测一次，平时显示检测值（尾数 SG 式微跳），
    /// 命中 1.048596 先乱抖再收束，辉光增强，亮出 STEINS GATE，保持一个完整检测周期。
    /// </summary>
    private void UpdateDivergence()
    {
        var now = DateTime.UtcNow;

        // 检测按时间差触发：重启、窗口藏过、锁过都不多测，到期补检一次。
        if (_divergence.LastDetect is not { } last || now - last >= DetectInterval)
        {
            Detect(now);
        }

        var steins = _divergence.SteinsGateUntil is { } until && now < until;
        var shaking = steins && _divergence.ShakeUntil is { } shake && now < shake;

        ApplySteinsAmbience(steins);
        ShowCaption(steins && !shaking);
        UpdateWindowHeight(steins && !shaking);

        // 显示值：命中期抖动窗口内随机乱跳，抖完收束 1.048596 不再动；
        // 平时前五位稳定，尾数持续微跳，探测器就是这个跳法。
        var value = steins
            ? shaking ? _rng.Next(0, DivergenceMax + 1) : SteinsGateValue
            : _divergence.Value - _divergence.Value % 10 + _rng.Next(10);

        ShowDivergence(value);
    }

    /// <summary>
    /// 一次世界线检测：先抽命运石之门几率，没中再抽其他特殊世界线几率（随机到达一条已知线），
    /// 都没中就纯随机，结果落盘。两档几率同时抽中时各让一半，别让必中把另一档永远压死。
    /// </summary>
    private void Detect(DateTime now)
    {
        var odds = Math.Max(1, _applied.DivergenceOdds);
        var otherOdds = Math.Max(1, _applied.OtherOdds);
        var otherLine = KnownLines[_rng.Next(KnownLines.Length)];
        while (otherLine.Value == SteinsGateValue)
        {
            // 其他档位不该抽走命运石之门那条，它有专属几率管着。
            otherLine = KnownLines[_rng.Next(KnownLines.Length)];
        }

        var hitSteins = _rng.Next(odds) == 0;
        var hitOther = _rng.Next(otherOdds) == 0;

        _divergence = hitSteins && (!hitOther || _rng.Next(2) == 0)
            ? _divergence with
            {
                Value = SteinsGateValue,
                SteinsGateUntil = now + DetectInterval,
                ShakeUntil = now + TimeSpan.FromSeconds(2.5),
                LastDetect = now
            }
            : hitOther
                ? _divergence with
                {
                    Value = otherLine.Value,
                    SteinsGateUntil = null,
                    ShakeUntil = null,
                    LastDetect = now
                }
                : _divergence with
                {
                    Value = _rng.Next(0, DivergenceMax + 1),
                    SteinsGateUntil = null,
                    ShakeUntil = null,
                    LastDetect = now
                };
        SaveDivergence();
        RecordArrival(_divergence.Value);
        PlayDivergenceSound();
    }

    private MediaPlayer? _soundPlayer;

    /// <summary>世界线变动提示音：mp3 嵌在 DLL 里，播之前释放到缓存，MediaPlayer 播文件。挂了别影响探测主流程。</summary>
    private void PlayDivergenceSound()
    {
        if (_divergence.Sound == "无声")
        {
            _soundPlayer?.Close();
            return;
        }

        try
        {
            // 播放器还握着上轮的缓存文件句柄，必须先关，覆盖写才不会被锁死在 IOException 上。
            _soundPlayer?.Close();

            var path = EnsureSoundFile(SoundFileOf(_divergence.Sound));
            if (path is null)
            {
                LogSound("音效资源缺失");
                return;
            }

            _soundPlayer ??= new MediaPlayer();
            _soundPlayer.MediaFailed += (_, e) => LogSound($"MediaFailed: {e.ErrorException.Message}");
            _soundPlayer.Open(new Uri(path));
            _soundPlayer.Play();
        }
        catch (Exception exception)
        {
            LogSound(exception.Message);
        }
    }

    /// <summary>音效链路的失败记录，只在出问题时追加一行，拿来排查"调了几率但没响"这类反馈。</summary>
    private static void LogSound(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DimensionalRadio", "plugins-data");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "nixie-clock-sound.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch
        {
            // 连日志都写不进去就算了。
        }
    }

    private static string SoundFileOf(string setting) => setting switch
    {
        "铃羽" => "suzuha-ohha.mp3",
        "嘟嘟噜" => "mayuri-tuturu.mp3",
        _ => "divergence-default.mp3"
    };

    private static string? EnsureSoundFile(string fileName)
    {
        var assembly = typeof(NixieClockWindow).Assembly;
        using var stream = assembly.GetManifestResourceStream($"{assembly.GetName().Name}.assets.sounds.{fileName}");
        if (stream is null) return null;

        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DimensionalRadio", "plugins-data", "sounds");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        // 每次都覆盖：素材跟着 DLL 版本走，换素材不用清缓存。
        using var file = File.Create(path);
        stream.CopyTo(file);
        return path;
    }

    /// <summary>把整数变动率（0..2999999）拆成整数位加六位小数，逐管比对换图。</summary>
    private void ShowDivergence(int value)
    {
        int[] digits =
        [
            value / 1000000,
            value / 100000 % 10,
            value / 10000 % 10,
            value / 1000 % 10,
            value / 100 % 10,
            value / 10 % 10,
            value % 10
        ];

        for (var index = 0; index < _tubes.Length; index++)
        {
            // 管子比位数多就熄掉，模式切换瞬间不留上一副牌面的残影。
            var digit = index < digits.Length ? digits[index] : -1;
            if (digit == _shown[index]) continue;

            _shown[index] = digit;
            SetTube(_tubes[index], digit);
        }
    }

    /// <summary>命中期的辉光增强：管行外面包一圈琥珀光晕，退出命中期就摘掉。</summary>
    private void ApplySteinsAmbience(bool on)
    {
        if (on && _frame.Effect is null)
        {
            _frame.Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(0xFF, 0xA0, 0x33),
                BlurRadius = _applied.TubeHeight * 0.35,
                ShadowDepth = 0,
                Opacity = 0.85
            };
        }
        else if (!on && _frame.Effect is not null)
        {
            _frame.Effect = null;
        }
    }

    /// <summary>彩蛋字幕：命中期亮出 STEINS GATE 和 El psy congroo.，淡入一次，结束就收。</summary>
    private void ShowCaption(bool show)
    {
        var target = show ? Visibility.Visible : Visibility.Collapsed;
        if (_captionTitle.Visibility == target) return;

        _captionTitle.Visibility = target;
        _captionSub.Visibility = target;
        if (show)
        {
            foreach (var block in new[] { _captionTitle, _captionSub })
            {
                block.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(800)));
            }
        }
        else
        {
            _captionTitle.BeginAnimation(OpacityProperty, null);
            _captionSub.BeginAnimation(OpacityProperty, null);
        }
    }

    private static DivergenceState LoadDivergence()
    {
        try
        {
            if (!File.Exists(DivergencePath)) return new DivergenceState(null, 0, null, null, "默认");
            return JsonSerializer.Deserialize<DivergenceState>(File.ReadAllText(DivergencePath)) is { } state
                ? state with { Sound = state.Sound ?? "默认" }
                : new DivergenceState(null, 0, null, null, "默认");
        }
        catch
        {
            return new DivergenceState(null, 0, null, null, "默认");
        }
    }

    private void SaveDivergence()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DivergencePath)!);
            File.WriteAllText(DivergencePath, JsonSerializer.Serialize(_divergence));
        }
        catch
        {
            // 存不进去就算了，下次检测再写。
        }
    }

    /// <summary>命中已知世界线就在 LOG 里追加一条到达记录，没对上表的检测值不记。</summary>
    private void RecordArrival(int value)
    {
        try
        {
            var name = KnownLines.FirstOrDefault(line => line.Value == value).Name;
            if (name is null) return;

            var records = File.Exists(ArrivalLogPath)
                ? JsonSerializer.Deserialize<List<ArrivalRecord>>(File.ReadAllText(ArrivalLogPath)) ?? []
                : [];
            records.Add(new ArrivalRecord(DateTime.Now, value, name));
            Directory.CreateDirectory(Path.GetDirectoryName(ArrivalLogPath)!);
            File.WriteAllText(ArrivalLogPath, JsonSerializer.Serialize(records, LogJsonOptions));
        }
        catch
        {
            // 记录写不进去就算了（比如文件正被打开看），别影响探测主流程。
        }
    }

    /// <summary>打开到达记录：文件还没建过就先落一个空 LOG，再用系统默认程序打开。</summary>
    private static void OpenArrivalLog()
    {
        try
        {
            if (!File.Exists(ArrivalLogPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ArrivalLogPath)!);
                File.WriteAllText(ArrivalLogPath, "[]");
            }

            Process.Start(new ProcessStartInfo(ArrivalLogPath) { UseShellExecute = true });
        }
        catch
        {
            // 打不开就算了。
        }
    }

    private static FontFamily? _bonxFont;

    /// <summary>
    /// 彩蛋英文字体（西梅时钟同款 BONX）。.NET Core WPF 认不得"路径#族名"这类 FontFamily 构造
    /// （渲染时静默回退默认字体，实测过），唯一稳的路是 Fonts.GetFontFamilies 按文件枚举，
    /// 它返回的族才真正绑定到文件。挂不上就退回默认字体，不炸。
    /// </summary>
    private static FontFamily? LoadBonxFont()
    {
        if (_bonxFont is not null) return _bonxFont;

        try
        {
            var assembly = typeof(NixieClockWindow).Assembly;
            using var stream = assembly.GetManifestResourceStream($"{assembly.GetName().Name}.assets.BONX-AltMedium.otf");
            if (stream is null) return null;

            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DimensionalRadio", "plugins-data", "fonts");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "BONX-AltMedium.otf");
            if (!File.Exists(path))
            {
                using var file = File.Create(path);
                stream.CopyTo(file);
            }

            _bonxFont = Fonts.GetFontFamilies(new Uri(path)).FirstOrDefault();
        }
        catch
        {
            _bonxFont = null;
        }
        return _bonxFont;
    }

    /// <summary>开关项：勾选标当前状态，点了写反值。</summary>
    private MenuItem ToggleItem(string header, bool on, string key)
    {
        var item = new MenuItem { Header = header, IsChecked = on };
        item.Click += (_, _) => _writeSetting(key, on ? "false" : "true");
        return item;
    }

    /// <summary>右键菜单入口：窗口空白和锁钮都走这里，锁定时只有锁钮能点到。</summary>
    private void OpenMenu()
    {
        var config = _applied;
        var menu = new ContextMenu();

        if (config.DivergenceMode)
        {
            BuildDivergenceMenu(menu, config);
        }
        else
        {
            BuildClockMenu(menu, config);
        }

        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>底框开关按当前状态写反动作，别给人看一个和实际对不上的字。</summary>
    private MenuItem BackgroundItem(NixieConfig config)
    {
        var item = new MenuItem { Header = config.ShowBackground ? "关闭底框" : "开启底框" };
        item.Click += (_, _) => _writeSetting("show-background", config.ShowBackground ? "false" : "true");
        return item;
    }

    /// <summary>穿透开关写成“下一步做什么”，现在透就写关闭，没透就写开启。</summary>
    private MenuItem ClickThroughItem(NixieConfig config)
    {
        var item = new MenuItem { Header = config.ClickThrough ? "关闭点击穿透" : "开启点击穿透" };
        item.Click += (_, _) => _writeSetting("click-through", config.ClickThrough ? "false" : "true");
        return item;
    }

    /// <summary>普通时钟的右键菜单，彩蛋不在这里露脸。</summary>
    private void BuildClockMenu(ContextMenu menu, NixieConfig config)
    {
        // 尺寸三档，当前档打勾；点了写回字面值，宿主喊重摆。
        var size = new MenuItem { Header = "时钟尺寸" };
        foreach (var (label, height) in new[] { ("小", 96.0), ("中", 130.0), ("大", 176.0) })
        {
            var item = new MenuItem { Header = label, IsChecked = Math.Abs(config.TubeHeight - height) < 0.01 };
            var value = label;
            item.Click += (_, _) => _writeSetting("clock-size", value);
            size.Items.Add(item);
        }
        menu.Items.Add(size);

        menu.Items.Add(ToggleItem("显示秒数", config.ShowSeconds, "show-seconds"));
        menu.Items.Add(ToggleItem("24 小时制", config.Use24Hour, "use-24-hour"));
        menu.Items.Add(ToggleItem("固定于桌面", config.PinToDesktop, "pinToDesktop"));
        menu.Items.Add(ToggleItem("窗口置顶", config.Topmost, "always-on-top"));
        menu.Items.Add(BackgroundItem(config));
        menu.Items.Add(ClickThroughItem(config));
        menu.Items.Add(ToggleItem("锁定位置", config.Locked, "locked"));

        menu.Items.Add(new Separator());

        AddExitItem(menu);
    }

    /// <summary>探测器模式的右键菜单：仪器音效分组加通用开关。</summary>
    private void BuildDivergenceMenu(ContextMenu menu, NixieConfig config)
    {
        // 仪器音效：点一下就切档并当场试播一遍，选档存进彩蛋状态文件，跨重启还在。
        var soundMenu = new MenuItem { Header = "仪器音效" };
        foreach (var label in new[] { "默认", "铃羽", "嘟嘟噜", "无声" })
        {
            var item = new MenuItem { Header = label, IsChecked = _divergence.Sound == label };
            var picked = label;
            item.Click += (_, _) =>
            {
                _divergence = _divergence with { Sound = picked };
                SaveDivergence();
                PlayDivergenceSound();
            };
            soundMenu.Items.Add(item);
        }
        menu.Items.Add(soundMenu);

        // 到达记录：检测命中已知世界线就落一条 LOG，点开用系统默认程序看。
        var logItem = new MenuItem { Header = "世界线到达记录" };
        logItem.Click += (_, _) => OpenArrivalLog();
        menu.Items.Add(logItem);

        menu.Items.Add(new Separator());

        menu.Items.Add(ToggleItem("固定于桌面", config.PinToDesktop, "pinToDesktop"));
        menu.Items.Add(ToggleItem("窗口置顶", config.Topmost, "always-on-top"));
        menu.Items.Add(BackgroundItem(config));
        menu.Items.Add(ClickThroughItem(config));
        menu.Items.Add(ToggleItem("锁定位置", config.Locked, "locked"));

        menu.Items.Add(new Separator());

        AddExitItem(menu);
    }

    private void AddExitItem(ContextMenu menu)
    {
        var exit = new MenuItem { Header = "退出" };
        exit.Click += (_, _) => _writeSetting("enabled", "false");
        menu.Items.Add(exit);
    }

    /// <summary>没拖过就顶部居中；拖过落回记忆的位置。</summary>
    private void Place()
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
        Top = area.Top + 36;
        _placed = true;
    }

    private void Remember()
    {
        if (_closed || !IsVisible) return;

        UpdateButtonEdge();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
            var memory = new NixieWindowMemory(Left, Top, Manual: true);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(memory));
        }
        catch
        {
            // 记忆写不进去就算了，别让日志问题影响时钟本身。
        }
    }

    private static NixieWindowMemory? ReadMemory()
    {
        try
        {
            if (!File.Exists(MemoryPath)) return null;
            return JsonSerializer.Deserialize<NixieWindowMemory>(File.ReadAllText(MemoryPath));
        }
        catch
        {
            return null;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _soundPlayer?.Close();
        _soundPlayer = null;
        _closed = true;
        _tick.Stop();
        _lane.Children.Clear();
        _tubes = [];
        base.OnClosed(e);
    }

    private Action? _applyDesktopPin;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern void SetWindowLong(IntPtr hwnd, int index, int value);

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
