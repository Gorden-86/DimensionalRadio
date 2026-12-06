using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 任务栏上方的桌面歌词：半透明深色圆角卡片，白字原文加一句副行。
///
/// 有歌播就展开，暂停或没歌就缩成一条小横杠；横条悬停会展开亮出"暂无播放"，鼠标走了再收回去。
/// 窗口不进任务栏、不抢焦点；分层窗口整片透明像素天然穿透，只有卡片和横条热区接鼠标，
/// 不用 WS_EX_TRANSPARENT 整窗穿透 —— 要 hover 就得留一块接得到鼠标的地方。
/// 开关在主程序设置里，桌面上不放任何按钮。
/// </summary>
public partial class DesktopLyricsWindow : Window
{
    // 贴着工作区底边放：任务栏在底边就是贴任务栏，任务栏在侧边就是贴屏幕底。
    private const double BottomGap = 12;
    private const double MaxCardWidth = 840;
    private const double WindowHeightValue = 176;
    private const double EdgePadding = 24;

    // 切行文字过渡动效参数：
    // 飞行弹簧 240ms 落定，退场 150ms 原地淡出模糊，进场 200ms 从下方 0.12em 浮起，
    // 40ms 起拍每字错开 8ms；字多时错峰间隔自动压缩，整句进场最迟 200ms 内开完工。
    private const int FlightMs = 240;
    private const int ExitMs = 150;
    private const int EnterMs = 200;
    private const int EnterDelayBase = 40;
    private const int EnterDelayStep = 8;
    private const int MaxStaggerMs = 160;
    private const double BlurPx = 6;

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    // 悬停展开的"暂无播放"文案，悬停热区停留这么久才算真想看，掠过不闪卡。
    private const string NoPlaybackText = "暂无播放";
    private const int HoverDelayMs = 120;

    // 鼠标出了卡片和热区还要停这么久才真收 —— 接触面上手一抖就出界又回来，
    // 这段是缓冲带，抖动会被下一下 MouseEnter 取消，不会反复横跳。
    private const int HoverLeaveDelayMs = 260;

    private const int ExpandMs = 220;
    private const int CollapseMs = 180;

    private static readonly Color FadedWhite = Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF);

    // 默认白字，加载后由屏幕取色决定要不要翻成深字和浅色卡片。
    private Brush _primary = Brushes.White;
    private Brush _faded = Paint(FadedWhite);
    private Brush _sub = Paint(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
    private readonly AdaptiveToneWatcher _toneWatcher;

    private readonly LyricsBoard _board;

    // 底层正文的逐字块，量字格和给飞字对位置都靠它们。
    private readonly List<Run> _runs = [];

    // 当前句每个字的格子，扫描裁剪的 x 边界从这推。
    private Rect[]? _rects;

    // 已提交的扫描动画链和提交时刻：句没变、时间轴没漂就不再提交。
    private IReadOnlyList<ScanWord>? _scanWords;
    private DateTimeOffset _scanAt;
    private double _scanElapsed;

    // 排版版本号：ResizeCard 动过尺寸，格子就得重量、扫描链得重提。
    private int _layoutVersion;
    private int _scanVersion;

    private string _text = string.Empty;
    private bool _expanded;

    // 悬停展开出来的"暂无播放"卡：数据层每 16 毫秒喊一次"没在播"，这块要靠它拦住不被收回去。
    private bool _hoverExpanded;
    private bool _playing;

    // 悬停防抖：鼠标在热区停够 HoverDelayMs 才展开，掠过去不闪。
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(HoverDelayMs) };

    // 离开防抖：出了卡片和热区停够 HoverLeaveDelayMs 才真收，接触面上的抖动来回取消。
    private readonly DispatcherTimer _leaveTimer = new() { Interval = TimeSpan.FromMilliseconds(HoverLeaveDelayMs) };

    // 连着换词时，上一轮飞行动画的收尾不能把这一轮的弄掉。
    private int _morphSerial;

    // 调试模式：歌词插件设置页「开发者选项」抽屉里的 debug 开关。开着的时候
    // 每次换词把计划落点、实际落点、揭幕行位差全写进日志。
    private readonly List<DebugGlyph> _debugGlyphs = [];

    private sealed record DebugGlyph(TextBlock Block, char Char, Point Planned, int NewIndex);

    private readonly Func<bool> _debugOn;
    private bool _autoInverse;

    /// <summary>只在程序集里创建，LyricsBoard 是 internal 的，构造也跟着 internal。</summary>
    internal DesktopLyricsWindow(LyricsBoard board, Func<bool> debugOn, bool autoInverse)
    {
        InitializeComponent();

        _board = board;
        _debugOn = debugOn;
        _autoInverse = autoInverse;
        _board.Updated += Apply;

        var area = SystemParameters.WorkArea;
        Width = Math.Min(MaxCardWidth + EdgePadding * 2, area.Width - 48);
        Height = WindowHeightValue;
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Bottom - Height - BottomGap;

        Card.MaxWidth = Width - EdgePadding * 2;

        _toneWatcher = new AdaptiveToneWatcher(this, () => _expanded, ToneRegions, ApplyTone);
        _toneWatcher.SetEnabled(_autoInverse);
        ApplyTone(true);

        Loaded += OnLoaded;

        // 悬停展开：鼠标在横条热区停够防抖时长才亮卡，掠过不闪；真歌词卡不归鼠标管。
        // 收起也挂防抖：出了卡片或热区要停够时长才真收，接触面上的手抖来回取消，
        // 不然边界 ±1px 就能横跳到天荒地老。热区在悬停卡展开期间保持命中，
        // 鼠标落在卡片两翼不算离开，收起的判定范围 = 卡片 ∪ 热区。
        IdleHit.MouseEnter += (_, _) =>
        {
            _leaveTimer.Stop();
            _hoverTimer.Start();
        };
        IdleHit.MouseLeave += (_, _) =>
        {
            _hoverTimer.Stop();
            _leaveTimer.Start();
        };
        Card.MouseEnter += (_, _) => _leaveTimer.Stop();
        Card.MouseLeave += (_, _) => _leaveTimer.Start();

        // 右键选歌词来源：卡片和横条热区都能弹，菜单现拉现建，来源陆续交词自动跟上。
        Card.ContextMenuOpening += BuildSourceMenu;
        IdleHit.ContextMenuOpening += BuildSourceMenu;
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();

            if (_playing || (_expanded && !_hoverExpanded)) return;

            HoverExpand();
        };
        _leaveTimer.Tick += (_, _) =>
        {
            _leaveTimer.Stop();
            HoverCollapse();
        };

        // 窗口藏起来时别再每 16 毫秒白算一遍。
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _board.Start();
                _toneWatcher.Refresh();
            }
            else
            {
                _board.Stop();
            }
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        IdleHit.Visibility = Visibility.Visible;
        IdleBar.Visibility = Visibility.Visible;
        IdleBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        _toneWatcher.Refresh();
    }

    /// <summary>窗口上沿的一条取色带。卡片贴底，这条离卡片和投影都够远，读到的是背后的桌面。</summary>
    private IReadOnlyList<Int32Rect> ToneRegions()
    {
        var window = AdaptiveLyricsTone.PhysicalBounds(this);
        if (window.Width <= 0) return [];

        var dpi = VisualTreeHelper.GetDpi(this);
        var padding = Math.Max(4, (int)Math.Round(24 * dpi.DpiScaleX));
        var height = Math.Max(8, (int)Math.Round(12 * dpi.DpiScaleY));

        return [new Int32Rect(window.X + padding, window.Y + 4, window.Width - padding * 2, height)];
    }

    /// <summary>设置页关掉自动反色就回到固定白字，重新打开时重新取一次背景色。</summary>
    internal void SetAutoInverse(bool enabled)
    {
        if (_autoInverse == enabled) return;

        _autoInverse = enabled;
        _toneWatcher.SetEnabled(enabled);

        if (!enabled) ApplyTone(true);
    }

    /// <summary>换一套字色。深底用白字配深卡，浅底用墨黑字配柔雾白卡+白边光晕，避免反色发灰。</summary>
    private void ApplyTone(bool useLightText)
    {
        var palette = AdaptiveLyricsPalette.For(useLightText);
        _primary = Paint(palette.Text);
        _faded = Paint(palette.TextWithAlpha(useLightText ? (byte)0x8C : (byte)0xA8));
        _sub = Paint(palette.TextWithAlpha(useLightText ? (byte)0xB8 : (byte)0xE0));

        var textHalo = new DropShadowEffect
        {
            Color = palette.Shadow,
            ShadowDepth = 0,
            BlurRadius = useLightText ? 3.0 : 3.6,
            Opacity = useLightText ? 0.55 : 0.88,
            RenderingBias = RenderingBias.Performance
        };
        textHalo.Freeze();

        OriginalText.Foreground = _primary;
        ScanText.Foreground = _primary;
        DetailText.Foreground = _sub;
        DetailGhost.Foreground = _sub;
        RomanText.Foreground = _sub;
        RomanGhost.Foreground = _sub;

        OriginalText.Effect = textHalo;
        ScanText.Effect = textHalo;
        DetailText.Effect = textHalo;
        RomanText.Effect = textHalo;

        Card.Background = Paint(palette.Card);
        Card.BorderBrush = Paint(palette.CardBorder);

        foreach (var run in OriginalText.Inlines.OfType<Run>())
            run.Foreground = _faded;

        foreach (var run in ScanText.Inlines.OfType<Run>())
            run.Foreground = _primary;

        foreach (var glyph in MorphLayer.Children.OfType<TextBlock>())
            glyph.Foreground = _faded;
    }

    private static Brush Paint(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 工具窗口 + 不激活。整片透明像素在分层窗口里天然穿透，桌面点击照常过；
        // 卡片和横条热区这两块接鼠标，悬停展开靠的就是它们。
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle);
        SetWindowLongPtr(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
    }

    private void Apply(LyricFrame frame)
    {
        _playing = frame.Playing;

        if (!frame.Playing)
        {
            Collapse();
            return;
        }

        // 播放回来了，悬停展开的"暂无播放"卡直接让位：卡片已经在展开态，正文无缝换成歌词。
        _hoverExpanded = false;
        IdleHit.Visibility = Visibility.Collapsed;

        Expand();

        // 副行先换成新内容，换词量卡片尺寸时才能把副行一起算进去。
        var subsChanged = SetSub(DetailHost, DetailGhost, DetailText, DetailRise, frame.Translation);
        subsChanged |= SetSub(RomanHost, RomanGhost, RomanText, RomanRise, frame.Romanization);

        if (!string.Equals(_text, frame.Text, StringComparison.Ordinal))
        {
            SwapLine(frame.Text);
        }
        else if (subsChanged)
        {
            // 只有副行变了：卡片宽高跟着走一遍，正文不动。
            ResizeCard();
        }

        Scan(frame);
    }

    /// <summary>
    /// 一行副行：内容变了先让旧字原地糊掉（150ms，跟主行退场一个节奏），
    /// 新字再上浮淡入（200ms，跟主行进场一个节奏）；空了整行收掉。返回有没有变化。
    /// 旧字靠残影层装着淡出 —— 文本一换旧字就没了，必须有个影子替它演完退场。
    /// 残影基础透明度是 0，动画 1 → 0 走完自动隐形，连发被顶掉也不会闪。
    /// </summary>
    private static bool SetSub(Grid host, TextBlock ghost, TextBlock block, TranslateTransform rise, string? content)
    {
        var text = content ?? string.Empty;

        if (string.Equals(block.Text, text, StringComparison.Ordinal)) return false;

        var wasVisible = host.Visibility == Visibility.Visible;

        if (wasVisible && block.Text.Length > 0)
        {
            ghost.Text = block.Text;
            ghost.Visibility = Visibility.Visible;
            ghost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(ExitMs))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            ghost.Visibility = Visibility.Collapsed;
            ghost.BeginAnimation(OpacityProperty, null);
        }

        block.Text = text;

        var visible = !string.IsNullOrWhiteSpace(text);
        host.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        block.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        if (visible)
        {
            block.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(EnterMs))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
            rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(2, 0, TimeSpan.FromMilliseconds(EnterMs))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            block.BeginAnimation(OpacityProperty, null);
            rise.BeginAnimation(TranslateTransform.YProperty, null);
        }

        return true;
    }

    /// <summary>
    /// 换一句词。新旧两边按最长公共子序列对一遍，能对上的字不消失，
    /// 无论多远都滑到它在下一句里的位置；对不上的，旧的 150ms 原地糊掉，
    /// 新的从下方 2px 处错开浮进来。
    ///
    /// 位置不另外算，直接问 TextBlock 的排版结果 —— 自己量一遍跟真正画出来的差上百像素。
    /// 旧字的位置要在重建之前量，量完旧内容还在 OriginalText 里，不用留镜像。
    /// </summary>
    private void SwapLine(string text)
    {
        var oldText = _text;
        _text = text;

        _morphSerial++;
        MorphLayer.Children.Clear();
        MainHost.BeginAnimation(OpacityProperty, null);

        var hasOld = !string.IsNullOrEmpty(oldText);
        var oldRects = hasOld ? CharRects(oldText.Length) : [];

        var oldCardWidth = Card.ActualWidth;
        var oldCardHeight = Card.ActualHeight;

        BuildRuns(text);

        // 卡片跟着内容改宽高：量出放得下整行的尺寸（超长按上限折行），从旧尺寸带 320ms 弹簧动画过渡。
        ResizeCard();

        // 新内容按最终尺寸排版，量出的落点就是揭幕后的位置。
        // LineHost 已经在 ResizeCard 里按最终尺寸钉住了，盒子动画时坐标不会中途变。
        _rects = CharRects(text.Length);
        var newRects = _rects;
        _scanVersion = _layoutVersion;

        if (hasOld)
        {
            // 旧字是按旧排版量的，卡片尺寸一步到位后原点挪了：横向挪宽差的一半，
            // 纵向贴底、内容顶对齐，挪的是整个高度差。
            var shiftX = (Card.ActualWidth - oldCardWidth) / 2;
            var shiftY = Card.ActualHeight - oldCardHeight;

            if (shiftX != 0 || shiftY != 0)
            {
                for (var index = 0; index < oldRects.Length; index++)
                {
                    if (oldRects[index].IsEmpty) continue;

                    var rect = oldRects[index];
                    oldRects[index] = new Rect(rect.X + shiftX, rect.Y + shiftY, rect.Width, rect.Height);
                }
            }
        }
        var pairs = hasOld ? Match(oldText, text, oldRects, newRects) : [];

        var debug = _debugOn();
        _debugGlyphs.Clear();

        if (debug)
        {
            var scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            RadioLog.Info($"[歌词morph] 旧“{oldText}” → 新“{text}”，DPI {scale:0.##}，" +
                $"卡片 {oldCardWidth:0.#}×{oldCardHeight:0.#} → {Card.ActualWidth:0.#}×{Card.ActualHeight:0.#}，" +
                $"原点 X{(Card.ActualWidth - oldCardWidth) / 2:+0.#;-0.#;0} Y{Card.ActualHeight - oldCardHeight:+0.#;-0.#;0}");
        }

        Morph(hasOld, oldText, text, pairs, oldRects, newRects, debug);
    }

    /// <summary>
    /// 卡片宽高跟着内容走：宽度 = 三行里最长的一行（超长按 MaxWidth 封顶），高度按行数直接算。
    /// 行宽用 FormattedText 分行直接量，不走 Measure —— Measure 的结果会被上一轮排版状态带偏。
    /// 宽度多给 1px 余量：DPI 缩放下排版取整会截掉零点几像素，差这一点就冒出省略号。
    /// 尺寸一步到位，不做动画 —— 盒子一边长一边飞字，新字会先悬在卡片外面，看着就是乱飞。
    /// </summary>
    private void ResizeCard()
    {
        // 钉住的旧排版不参加量算，先放开再量。
        LineHost.Width = double.NaN;
        LineHost.Height = double.NaN;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // 正文不能用 OriginalText.Text 量 —— BuildRuns 把内容拆进 Inlines 后，
        // Text 属性永远返回空串，量出来是 0，卡片宽度全被译文顶了，
        // 正文放不下就被省略号截短，看起来就是"歌名变短"。量当前句 _text。
        var content = Math.Max(
            TextWidth(_text, OriginalText.FontSize, FaceOf(OriginalText), dpi),
            Math.Max(
                TextWidth(DetailText.Text, DetailText.FontSize, FaceOf(DetailText), dpi),
                TextWidth(RomanText.Text, RomanText.FontSize, FaceOf(RomanText), dpi)));

        var horizontal = Card.Padding.Left + Card.Padding.Right
            + Card.BorderThickness.Left + Card.BorderThickness.Right;
        var vertical = Card.Padding.Top + Card.Padding.Bottom
            + Card.BorderThickness.Top + Card.BorderThickness.Bottom;

        var width = Math.Min(Card.MaxWidth, content + horizontal + 1);
        var height = vertical + OriginalText.LineHeight
            + (DetailHost.Visibility == Visibility.Visible ? DetailHost.Margin.Top + DetailText.LineHeight : 0)
            + (RomanHost.Visibility == Visibility.Visible ? RomanHost.Margin.Top + RomanText.LineHeight : 0);

        Card.Width = width;
        Card.Height = height;
        UpdateLayout();

        // 尺寸变了字格位置就变了，已提交的扫描裁剪框跟着作废，Scan 里会重量重提。
        _layoutVersion++;

        // 飞行期间钉住 LineHost，盒子里头不再重排，量好的落点不会中途变。
        LineHost.Width = OriginalText.ActualWidth;
        LineHost.Height = OriginalText.ActualHeight;
    }

    private static Typeface FaceOf(TextBlock block) =>
        new(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);

    /// <summary>一行字排开要多宽，FormattedText 直接量，和真正画出来的字形一致。</summary>
    private static double TextWidth(string text, double size, Typeface face, double pixelsPerDip)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;

        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            face, size, Brushes.Black, pixelsPerDip);

        return formatted.WidthIncludingTrailingWhitespace;
    }

    private void BuildRuns(string text)
    {
        OriginalText.Inlines.Clear();
        ScanText.Inlines.Clear();
        _runs.Clear();

        foreach (var piece in Split(text))
        {
            // 底层灰字负责量格和 morph 对位，顶层亮字负责被裁出"已唱"。
            var run = new Run(piece) { Foreground = _faded };
            OriginalText.Inlines.Add(run);
            ScanText.Inlines.Add(new Run(piece) { Foreground = _primary });
            _runs.Add(run);
        }
    }

    /// <summary>
    /// 每个字在 OriginalText 里占的格子。必须按 Run 自己的 ContentStart 逐字走 ——
    /// TextPointer 的 offset 单位是"符号"，Run 边界也占符号，拿全局字符序号去取
    /// 会越取越偏，量出来的格子互相重叠，飞起来全乱。Run 内部没有边界，offset 就是纯字符序号。
    /// </summary>
    private Rect[] CharRects(int length)
    {
        UpdateLayout();

        var rects = new Rect[length];
        var cursor = 0;

        foreach (var run in _runs)
        {
            var start = run.ContentStart;

            for (var offset = 0; offset < run.Text.Length && cursor < length; offset++, cursor++)
            {
                var pointer = start.GetPositionAtOffset(offset);
                rects[cursor] = pointer?.GetCharacterRect(LogicalDirection.Forward) ?? Rect.Empty;
            }
        }

        return rects;
    }

    /// <summary>
    /// 字符级飞行。动画期间正式那行藏着，全靠 Canvas 上一堆单字撑场面，
    /// 等最晚的那个进场字走完再露脸，中间不会有重影。
    /// </summary>
    private void Morph(bool hasOld, string oldText, string newText,
        List<(int Old, int New)> pairs, Rect[] oldRects, Rect[] newRects, bool debug)
    {
        var face = new Typeface(OriginalText.FontFamily, OriginalText.FontStyle,
            OriginalText.FontWeight, OriginalText.FontStretch);

        var targets = new Dictionary<int, int>();
        var used = new HashSet<int>();

        foreach (var (oldIndex, newIndex) in pairs)
        {
            targets[oldIndex] = newIndex;
            used.Add(newIndex);
        }

        var flightEase = new DampedSpringEase();
        var flightTime = TimeSpan.FromMilliseconds(FlightMs);

        if (hasOld)
        {
            for (var index = 0; index < oldText.Length; index++)
            {
                var from = oldRects[index];
                if (from.IsEmpty) continue;

                var block = Glyph(oldText[index], face);

                if (targets.TryGetValue(index, out var target) && !newRects[target].IsEmpty)
                {
                    // 留下来的字：无论多远都飞过去，这一步就是"不丢字"的由来。
                    var to = newRects[target];
                    Place(block, from.X, from.Y);
                    Shift(block, to.X - from.X, to.Y - from.Y, flightTime, flightEase);

                    if (debug)
                    {
                        RadioLog.Info($"[歌词morph] 飞 “{oldText[index]}” 老#{index}({from.X:0.#},{from.Y:0.#})" +
                            $" → 新#{target}({to.X:0.#},{to.Y:0.#})");
                        _debugGlyphs.Add(new DebugGlyph(block, oldText[index], new Point(to.X, to.Y), target));
                    }
                }
                else
                {
                    // 淘汰的字：原地糊掉，不挪窝。
                    Place(block, from.X, from.Y);
                    Exit(block);

                    if (debug)
                    {
                        RadioLog.Info($"[歌词morph] 退 “{oldText[index]}” 老#{index}@({from.X:0.#},{from.Y:0.#})");
                        _debugGlyphs.Add(new DebugGlyph(block, oldText[index], new Point(from.X, from.Y), -1));
                    }
                }
            }
        }

        // 新独有的字错开进场。字数多的时候把间隔压一压，
        // 整句的错峰总时长封顶，别让长句把换行拖成慢动作。
        var enterTotal = 0;

        for (var index = 0; index < newText.Length; index++)
        {
            if (!used.Contains(index) && !newRects[index].IsEmpty) enterTotal++;
        }

        var stagger = enterTotal > 1 ? Math.Min(EnterDelayStep, (double)MaxStaggerMs / (enterTotal - 1)) : 0;
        var rise = OriginalText.FontSize * 0.12;
        var enterCount = 0;

        for (var index = 0; index < newText.Length; index++)
        {
            if (used.Contains(index)) continue;

            var to = newRects[index];
            if (to.IsEmpty) continue;

            var delay = TimeSpan.FromMilliseconds(EnterDelayBase + stagger * enterCount);
            var block = Glyph(newText[index], face);
            Place(block, to.X, to.Y);
            Enter(block, delay, rise);
            enterCount++;

            if (debug)
            {
                RadioLog.Info($"[歌词morph] 进 “{newText[index]}” 新#{index}({to.X:0.#},{to.Y:0.#}) 延迟{delay.TotalMilliseconds:0}ms");
                _debugGlyphs.Add(new DebugGlyph(block, newText[index], new Point(to.X, to.Y), index));
            }
        }

        MainHost.Opacity = 0;

        var enterEndMs = enterCount == 0 ? 0 : EnterDelayBase + EnterDelayStep * (enterCount - 1) + EnterMs;
        var revealMs = Math.Max(FlightMs, enterEndMs) + 50;

        var serial = _morphSerial;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(revealMs) };

        timer.Tick += (_, _) =>
        {
            timer.Stop();

            if (serial != _morphSerial) return;

            // 揭幕前核对：飞行字实际落点 vs 计划落点，计划落点 vs 正式排版此刻的位置。
            // 两边都不差，露脸那一下才不会跳。
            if (_debugGlyphs.Count > 0)
            {
                var freshRects = CharRects(newText.Length);
                var worstLanding = 0.0;
                var worstLine = 0.0;

                foreach (var entry in _debugGlyphs)
                {
                    var transform = entry.Block.RenderTransform as TranslateTransform;
                    var actualX = Canvas.GetLeft(entry.Block) + (transform?.X ?? 0);
                    var actualY = Canvas.GetTop(entry.Block) + (transform?.Y ?? 0);
                    var landingError = Math.Abs(actualX - entry.Planned.X) + Math.Abs(actualY - entry.Planned.Y);

                    if (landingError > worstLanding) worstLanding = landingError;

                    string lineNote;

                    if (entry.NewIndex < 0)
                    {
                        lineNote = "（退场）";
                    }
                    else
                    {
                        var fresh = freshRects[entry.NewIndex];
                        var lineError = fresh.IsEmpty
                            ? double.NaN
                            : Math.Abs(fresh.X - entry.Planned.X) + Math.Abs(fresh.Y - entry.Planned.Y);

                        if (!double.IsNaN(lineError) && lineError > worstLine) worstLine = lineError;

                        lineNote = fresh.IsEmpty
                            ? " 行位？"
                            : $" 行差{lineError:0.#}（行({fresh.X:0.#},{fresh.Y:0.#})）";
                    }

                    RadioLog.Info($"[歌词morph] 落 “{entry.Char}” 应({entry.Planned.X:0.#},{entry.Planned.Y:0.#})" +
                        $" 实({actualX:0.#},{actualY:0.#}) 差{landingError:0.#}{lineNote}");
                }

                RadioLog.Info($"[歌词morph] 揭幕核对：落点最大差 {worstLanding:0.#}px，行位最大差 {worstLine:0.#}px");

                _debugGlyphs.Clear();
            }

            // 放开钉住的 LineHost，排出来的尺寸和钉着时一样，露脸不会跳。
            LineHost.Width = double.NaN;
            LineHost.Height = double.NaN;
            MorphLayer.Children.Clear();
            MainHost.Opacity = 1;
        };

        timer.Start();
    }

    /// <summary>飞行层里的一个字，字号字体和正式那行一模一样，落点才对得上。缓存成位图，平移时 GPU 直接搬，不重绘。</summary>
    private TextBlock Glyph(char ch, Typeface face)
    {
        var block = new TextBlock
        {
            Text = ch.ToString(),
            FontFamily = face.FontFamily,
            FontStyle = face.Style,
            FontWeight = face.Weight,
            FontStretch = face.Stretch,
            FontSize = OriginalText.FontSize,
            Foreground = _faded,
            LineHeight = OriginalText.LineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            IsHitTestVisible = false,
            CacheMode = new BitmapCache()
        };

        MorphLayer.Children.Add(block);

        return block;
    }

    /// <summary>
    /// 新旧两行里按顺序能对上的字。用最长公共子序列匹配，避免重复助词乱配到远处。
    /// 不做距离过滤 —— 一过滤，远距的共享字就得消失再出现，看起来就是丢字。
    /// </summary>
    private static List<(int Old, int New)> Match(string oldText, string newText, Rect[] oldRects, Rect[] newRects)
    {
        var rows = oldText.Length;
        var cols = newText.Length;

        if (rows == 0 || cols == 0) return [];

        var table = new int[rows + 1, cols + 1];

        for (var row = rows - 1; row >= 0; row--)
        {
            for (var col = cols - 1; col >= 0; col--)
            {
                table[row, col] = oldText[row] == newText[col]
                    ? table[row + 1, col + 1] + 1
                    : Math.Max(table[row + 1, col], table[row, col + 1]);
            }
        }

        var pairs = new List<(int, int)>();
        var rowIndex = 0;
        var colIndex = 0;

        while (rowIndex < rows && colIndex < cols)
        {
            if (oldText[rowIndex] == newText[colIndex])
            {
                if (!oldRects[rowIndex].IsEmpty && !newRects[colIndex].IsEmpty) pairs.Add((rowIndex, colIndex));
                rowIndex++;
                colIndex++;
            }
            else if (table[rowIndex + 1, colIndex] >= table[rowIndex, colIndex + 1])
            {
                rowIndex++;
            }
            else
            {
                colIndex++;
            }
        }

        return pairs;
    }

    private static void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
    }

    /// <summary>从当前位置滑一段距离，弹簧缓动。</summary>
    private static void Shift(UIElement element, double x, double y, TimeSpan duration, IEasingFunction ease)
    {
        var transform = new TranslateTransform();
        element.RenderTransform = transform;

        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, duration) { EasingFunction = ease });
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, duration) { EasingFunction = ease });
    }

    /// <summary>进场：从透明加 6px 模糊、下方 rise 处浮到落点，错开 delay 再开始，之前停在初态。</summary>
    private static void Enter(UIElement element, TimeSpan delay, double rise)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(EnterMs);

        element.Opacity = 0;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, duration)
        {
            BeginTime = delay,
            EasingFunction = ease
        });

        var blur = new BlurEffect { Radius = BlurPx };
        element.Effect = blur;
        blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(0, duration)
        {
            BeginTime = delay,
            EasingFunction = ease
        });

        var shift = new TranslateTransform { Y = rise };
        element.RenderTransform = shift;
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, duration)
        {
            BeginTime = delay,
            EasingFunction = ease
        });
    }

    /// <summary>退场：原地 150ms 糊掉淡出，不挪窝 —— 照人家 exit 的样子。</summary>
    private static void Exit(UIElement element)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(ExitMs);

        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, duration) { EasingFunction = ease });

        var blur = new BlurEffect();
        element.Effect = blur;
        blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(BlurPx, duration) { EasingFunction = ease });
    }

    /// <summary>
    /// 逐字扫描的提交口。动画链一句只提交一次，之后完全在渲染线程跑：
    /// 不占 UI 线程、不重绘文字、帧率跟显示器刷新率走。句没变、时间轴没漂
    /// （暂停、拖动、倍速都会造成漂）就不动它。
    /// </summary>
    private void Scan(LyricFrame frame)
    {
        var expected = _scanElapsed + (DateTimeOffset.Now - _scanAt).TotalSeconds;
        if (ReferenceEquals(_scanWords, frame.Words)
            && _scanVersion == _layoutVersion
            && Math.Abs(expected - frame.Elapsed) < 0.3)
        {
            return;
        }

        var words = frame.Words;

        if (words is null)
        {
            // 没逐字数据：不裁，整句常亮。
            ScanText.Clip = null;
            _scanWords = null;
            _scanAt = DateTimeOffset.Now;
            _scanElapsed = frame.Elapsed;
            _scanVersion = _layoutVersion;
            return;
        }

        // 排版动过（ResizeCard 换了卡片尺寸），旧格子全作废，重量一遍。
        if (_scanVersion != _layoutVersion || _rects is null)
        {
            _rects = CharRects(_text.Length);
        }

        var height = OriginalText.ActualHeight;
        var rects = _rects;
        if (rects.Length == 0 || height <= 0) return;

        // 底层灰字、顶层亮字，裁剪框从左往右推，"已唱"的宽度亮出来。
        var geometry = new RectangleGeometry(new Rect(0, 0, 0, height));
        ScanText.Clip = geometry;

        // 行宽拿正文实际绘制宽度：行尾格子可能量出来是空的，靠格子右缘兜不住行尾。
        var lineEnd = OriginalText.ActualWidth;

        var storyboard = new Storyboard { BeginTime = TimeSpan.FromSeconds(-frame.Elapsed) };
        var fromX = 0.0;
        var cursor = 0;

        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var last = Math.Min(cursor + word.Chars, rects.Length) - 1;
            var toX = last >= 0 && !rects[last].IsEmpty ? rects[last].X + rects[last].Width : fromX;

            // 逐字表常盖不住行尾的标点和空格（没有时间戳），扫到最后一个字时直接推到行宽，
            // 不然每次都留一截灰的，看起来就是"最后的字不亮"。
            if (i == words.Count - 1) toX = Math.Max(toX, lineEnd);

            var sweep = new RectAnimation(
                new Rect(0, 0, fromX, height),
                new Rect(0, 0, toX, height),
                TimeSpan.FromSeconds(Math.Max(0.01, word.End - word.Start)))
            { BeginTime = TimeSpan.FromSeconds(Math.Max(0, word.Start)) };

            Storyboard.SetTarget(sweep, ScanText);
            Storyboard.SetTargetProperty(sweep,
                new PropertyPath("(0).(1)", TextBlock.ClipProperty, RectangleGeometry.RectProperty));
            storyboard.Children.Add(sweep);

            fromX = toX;
            cursor += word.Chars;
        }

        if (_debugOn())
        {
            var tailRect = rects[^1].IsEmpty ? "空格子" : $"右缘 {rects[^1].X + rects[^1].Width:0.#}";
            RadioLog.Info($"[歌词扫描] “{_text}” 逐字覆盖 {cursor}/{rects.Length} 字，" +
                $"末字扫到 {fromX:0.#}，行宽 {lineEnd:0.#}，行尾格子 {tailRect}");
        }

        storyboard.Begin(ScanText, true);

        _scanWords = words;
        _scanAt = DateTimeOffset.Now;
        _scanElapsed = frame.Elapsed;
        _scanVersion = _layoutVersion;
    }

    /// <summary>
    /// 汉字、假名、全角标点一个字一块；剩下的（拉丁字母、数字、半角标点、空格）拼成整词，
    /// 免得英文以字母为单位一个个跳。
    /// </summary>
    private static List<string> Split(string text)
    {
        var parts = new List<string>();
        var latin = new StringBuilder();

        foreach (var ch in text)
        {
            if (IsWide(ch))
            {
                if (latin.Length > 0)
                {
                    parts.Add(latin.ToString());
                    latin.Clear();
                }

                parts.Add(ch.ToString());
            }
            else
            {
                latin.Append(ch);
            }
        }

        if (latin.Length > 0) parts.Add(latin.ToString());

        return parts;
    }

    private static bool IsWide(char c) =>
        c is >= '\u3040' and <= '\u30FF'
          or >= '\u3400' and <= '\u9FFF'
          or >= '\uF900' and <= '\uFAFF'
          or >= '\uFF00' and <= '\uFFEF';

    /// <summary>
    /// 展开：横条淡出让位，卡片从底部立起来（scaleY 0.5 → 1）带透明度一起进，
    /// 一个完整的"长出来"的动作，不是硬邦邦闪现。
    /// </summary>
    private void Expand()
    {
        if (_expanded) return;

        _expanded = true;
        IdleBar.BeginAnimation(OpacityProperty, new DoubleAnimation(IdleBar.Opacity, 0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
        Card.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(ExpandMs);

        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, 1, duration) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.5, 1, duration) { EasingFunction = ease });

        _toneWatcher.Refresh();
    }

    /// <summary>
    /// 收起：卡片缩回底部淡出，横条再淡回来；动画途中又开始放歌就不换了。
    /// 悬停展开的"暂无播放"卡不在这里收 —— 数据层每 16 毫秒喊一次没在播，
    /// 收它的只有鼠标离开。
    /// </summary>
    private void Collapse()
    {
        if (_hoverExpanded) return;

        if (!_expanded)
        {
            if (IdleBar.Visibility != Visibility.Visible)
            {
                Card.Visibility = Visibility.Collapsed;
                IdleHit.Visibility = Visibility.Visible;
                IdleBar.Visibility = Visibility.Visible;
            }

            return;
        }

        _expanded = false;

        // 收起时正飞着的字直接撤掉，等下一首再重来。
        _morphSerial++;
        MorphLayer.Children.Clear();
        LineHost.Width = double.NaN;
        LineHost.Height = double.NaN;
        MainHost.Opacity = 1;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(CollapseMs);

        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, duration) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.5, duration) { EasingFunction = ease });

        var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = ease };

        fade.Completed += (_, _) =>
        {
            if (_expanded) return;

            // 缩放动画清掉，别把 0.5 的残留值留在下一轮展开上。
            Card.Visibility = Visibility.Collapsed;
            CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            IdleHit.Visibility = Visibility.Visible;
            IdleBar.Visibility = Visibility.Visible;
            IdleBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        };

        Card.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>悬停展开：横条淡出让位给"暂无播放"卡，正文走一遍 morph 进场，跟真歌词一个待遇；副行清干净。
    /// 热区留着不动：它垫在卡片下层继续接鼠标，两翼不算离开，收起判定才完整。</summary>
    private void HoverExpand()
    {
        _hoverExpanded = true;

        Expand();
        SwapLine(NoPlaybackText);
        SetSub(DetailHost, DetailGhost, DetailText, DetailRise, null);
        SetSub(RomanHost, RomanGhost, RomanText, RomanRise, null);
    }

    /// <summary>鼠标离开卡片：悬停卡收回横条；真歌词卡不归鼠标管，走了也不收。</summary>
    private void HoverCollapse()
    {
        if (!_hoverExpanded) return;

        _hoverExpanded = false;
        Collapse();
    }

    /// <summary>
    /// 右键菜单现拉现建：「自动」加各来源，勾着锁定的那个。点谁锁谁，「自动」解锁回先到先用。
    /// </summary>
    private void BuildSourceMenu(object sender, ContextMenuEventArgs e)
    {
        var menu = new ContextMenu();

        menu.Items.Add(SourceItem("自动（先到先用）", null, _board.ActiveSource is null));

        foreach (var source in _board.Sources)
        {
            menu.Items.Add(SourceItem(source, source,
                string.Equals(_board.ActiveSource, source, StringComparison.Ordinal)));
        }

        ContextMenu = menu;
    }

    /// <summary>一个来源档位，勾号标当前锁定，点击即锁；source 是 null 就是自动。</summary>
    private MenuItem SourceItem(string header, string? source, bool locked)
    {
        var item = new MenuItem { Header = header, IsChecked = locked };

        item.Click += (_, _) => _board.SetSource(source);

        return item;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    /// <summary>
    /// 阻尼弹簧曲线（stiffness 300、damping 30、质量 1），
    /// 240ms 内走完 —— WPF 没有原生弹簧动画，用物理公式直接求解，收尾带一丝自然过冲。
    /// </summary>
    private sealed class DampedSpringEase : IEasingFunction
    {
        private const double SettleSeconds = 0.24;
        private const double Decay = 15.0;   // ζω
        private const double OmegaD = 8.66;  // ω√(1-ζ²)
        private const double Ratio = 1.732;  // ζω/ωd

        public double Ease(double normalizedTime)
        {
            if (normalizedTime <= 0) return 0;
            if (normalizedTime >= 1) return 1;

            var seconds = normalizedTime * SettleSeconds;
            var value = 1 - Math.Exp(-Decay * seconds) * (Math.Cos(OmegaD * seconds) + Ratio * Math.Sin(OmegaD * seconds));

            return value;
        }
    }
}
