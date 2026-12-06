// 苹果风多行歌词面板：当前行放大居中，上下几句淡着托底，逐字从左往右点亮。
// 透明无边框窗，不进任务栏、不抢焦点；位置可拖，拖过记在 plugins-data 里，下次启动回原地。
// 锁定后拖不动、右键不弹；右键菜单管锁定和退出。
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;
using DimensionalRadio.Plugins.Shared;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace DimensionalRadio.Plugins.LyricsPanel;

/// <summary>窗口位置的记忆。Manual 为真表示用户拖过，不再按默认落点摆。</summary>
internal sealed record PanelWindowMemory(double Left, double Top, bool Manual);

/// <summary>
/// 歌词面板窗口。词、行号、句内进度都由宿主每帧推过来，这里只管排版和动画：
/// 行固定槽高，当前行靠缩放变大（不触发重排），滚动用阻尼弹簧，逐字扫描照着桌面歌词卡那套裁剪做法。
/// </summary>
internal sealed class LyricsPanelWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    /// <summary>面板大小。固定不缩放，字号和槽距按这套尺寸配。</summary>
    private const double PanelWidth = 780;
    private const double PanelHeight = 420;

    /// <summary>每行的槽高：主字 30 + 副行两格 32 + 上下留白。有和声的歌多一格。</summary>
    private const double BaseSlot = 96;
    private const double EchoSlot = 112;

    /// <summary>主字一行的高度。</summary>
    private const double TextHeight = 30;

    /// <summary>当前行在面板里坐落的位置（占面板高度的比例）。</summary>
    private const double ActiveAnchor = 0.42;

    /// <summary>当前行放大到多少。只动渲染变换，不重排。</summary>
    private const double ActiveScale = 1.42;

    /// <summary>副行的位置：主字下面第一格，一格 16；和声→译文→罗马音自上而下排。</summary>
    private const double SubTop = 42;
    private const double SubStep = 16;

    /// <summary>间奏呼吸点参数，时序对齐 am-lyrics：3 颗点依次亮满后立刻弹收，并在下一句前 0.5s 提前收行。</summary>
    private const double GapSeconds = 3.5;
    private const double GapPulseSeconds = 4.0;
    private const double GapEntryFadeSeconds = 0.16;
    private const double GapEntryScaleSeconds = 0.40;
    private const double GapCollapseLeadSeconds = 0.50;
    private const double GapExitLeadSeconds = 0.35;
    private const double GapBreathMinScale = 0.85;
    private const double GapBreathMaxScale = 1.12;
    private const double GapExitPopScale = 1.20;
    private const double GapExitPopProgress = 0.35;
    private const double TranslationOpacity = 0.92;
    private const double RomanizationOpacity = 0.78;
    private const double SubOutlineBlur = 2.2;
    private const double BreathBase = 0.25;

    private static readonly FontFamily LyricsFont = new("Segoe UI, Microsoft YaHei UI");

    // 默认白字，加载后由屏幕取色决定要不要翻成深字。
    // _primary 管已唱字和非当前行底字；_glyphBase 管当前行未唱的字，透明度拉低才能看清逐字擦亮。
    private Brush _primary = Brushes.White;
    private Color _glyphBaseColor = Color.FromArgb(0x68, 0xFF, 0xFF, 0xFF);
    private DropShadowEffect _glyphShadow = GlyphShadow(Color.FromArgb(0xC0, 0x00, 0x00, 0x00), 0.32);
    private DropShadowEffect? _baseLineEffect;
    private Brush _sub = Frozen(new SolidColorBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF)));
    private readonly SolidColorBrush _breathFill = new(Colors.White);

    private static readonly string MemoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "lyrics-panel-window.json");

    private readonly Action<string, string> _writeSetting;
    private readonly Canvas _canvas = new() { Width = PanelWidth, Background = Brushes.Transparent };
    private readonly TranslateTransform _scroll = new();
    private readonly Canvas _viewport = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Grid _dots = new();
    private Ellipse[] _gapDots = [];
    private int _gapInsertRow = -1;
    private readonly AdaptiveToneWatcher _toneWatcher;

    // 和声三层：底字常在，唱过的字一层，正在唱的那个字单独一层。
    private readonly TextBlock _background = SubText(12.5, 0.75, FontWeights.Normal, null);
    private readonly TextBlock _backgroundDone = SubText(12.5, 1, FontWeights.Normal, null);
    private readonly TextBlock _backgroundCurrent = SubText(12.5, 1, FontWeights.Normal, null);

    // 和声整层单独包起来，进退场才能一起淡、一起位移，不跟逐字裁剪打架。
    private readonly Canvas _echoLayer = new() { Width = PanelWidth, Height = TextHeight };
    private readonly TranslateTransform _echoMove = new();
    private readonly ScaleTransform _echoScale = new(1, 1);
    private bool _echoShown;
    private int _echoEpoch;
    private string _echoText = string.Empty;

    private readonly ScaleTransform _dotsScale = new(1, 1);
    private static readonly BlurEffect GlyphGlow = CreateGlyphGlow();

    private readonly TextBlock _translation = SubText(12.5, TranslationOpacity);
    private readonly TextBlock _romanization = SubText(12, RomanizationOpacity);
    private readonly WindowChrome _chrome;
    private readonly Border _lockButton;
    private readonly TextBlock _lockGlyph;

    private LyricDocument? _document;
    private readonly List<LineView> _lines = [];
    private readonly List<int> _lyricRows = [];
    private double _slot = BaseSlot;
    private int _activeIndex = -2;
    private int _activeRow = -2;
    private bool _gap;
    private bool _gapCollapsing;
    private double _scrollY;
    private double _scrollVelocity;
    private double _scrollTarget;
    private long _lastSpringTick;
    private bool _shown;
    private bool _closed;
    private bool _locked;
    private bool _placed;
    private bool _showTranslation = true;
    private bool _showRomanization = true;
    private bool _showBackground = true;
    private bool _autoInverse = true;
    private bool _clickThrough;
    private bool _lockButtonVisible;
    private bool _buttonAtBottom;

    /// <summary>当前行的扫描时钟。主行用逐字视图直接按时间画，Storyboard 只留给和声的裁剪。</summary>
    private Storyboard? _sweep;
    private int _sweepIndex = -2;
    private double _sweepElapsed;
    private bool _sweepFrozen;

    private int _preFocusRow = -2;

    public LyricsPanelWindow(Func<string, string> readSetting, Action<string, string> writeSetting)
    {
        _writeSetting = writeSetting;
        _locked = readSetting("locked") is "1" or "true" or "True";
        _autoInverse = readSetting("autoInverse") is not ("0" or "false" or "False");

        var topmost = readSetting("topmost") is not ("0" or "false" or "False");
        if (topmost) Topmost = true;

        // 无边框透明窗；底子留一丝 alpha，防全透明像素被系统穿透。
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = PanelWidth;
        Height = PanelHeight;

        // 没歌时整块窗是隐形的，点它要能穿过去，不然桌面上白挨一块 780×420 的死区。
        Opacity = 0;

        _chrome = new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        };
        WindowChrome.SetWindowChrome(this, _chrome);

        _canvas.RenderTransform = _scroll;
        _viewport.Children.Add(_canvas);

        BuildDots();

        var echoGroup = new TransformGroup();
        echoGroup.Children.Add(_echoScale);
        echoGroup.Children.Add(_echoMove);
        _echoLayer.RenderTransform = echoGroup;
        _echoLayer.RenderTransformOrigin = new Point(0.5, 0.5);
        _echoLayer.IsHitTestVisible = false;
        _echoLayer.Opacity = 0;
        _echoLayer.Visibility = Visibility.Collapsed;
        foreach (var block in new[] { _background, _backgroundDone, _backgroundCurrent })
        {
            Canvas.SetLeft(block, 0);
            Canvas.SetTop(block, 0);
            _echoLayer.Children.Add(block);
        }

        _lockGlyph = new TextBlock
        {
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        // 位置锁钮照频谱与时钟同款：摆在面板顶部正中央，悬停浮现，点一下切换锁定。
        _lockButton = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 0, 0),
            Cursor = Cursors.Hand,
            Opacity = 0,
            Child = _lockGlyph
        };
        _lockButton.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            _writeSetting("locked", _locked ? "false" : "true");
        };
        _lockButton.MouseRightButtonUp += (_, args) =>
        {
            // 锁定且穿透时整窗只剩锁钮接鼠标，右键菜单也从这里进。
            args.Handled = true;
            OpenMenu();
        };
        UpdateLockVisual();

        var root = new Grid { Background = Brushes.Transparent };
        root.Children.Add(_viewport);
        root.Children.Add(_lockButton);
        Content = root;

        // 没开穿透时靠 WPF 悬停控制锁钮显隐；开了穿透由 PanelClickThrough 轮询接管，避免闪烁打架。
        MouseEnter += (_, _) =>
        {
            if (_shown && !ClickThroughActive) SetLockButtonVisible(true);
        };
        MouseLeave += (_, _) =>
        {
            if (!ClickThroughActive) SetLockButtonVisible(false);
        };

        _toneWatcher = new AdaptiveToneWatcher(this, () => _shown, ToneRegions, ApplyTone);
        _toneWatcher.SetEnabled(_autoInverse);
        ApplyTone(true);

        // 拖动认整个面板；锁定就是一块死面板。
        MouseLeftButtonDown += (_, _) =>
        {
            if (_locked) return;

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
                _toneWatcher.Refresh();
            }
        };

        MouseRightButtonUp += (_, _) =>
        {
            if (_locked) return;
            OpenMenu();
        };

        PlaceInitial();
        UpdateButtonEdge();
    }

    // —— 宿主窗口注册表 ——
    public bool Locked => _locked;

    public PanelBounds Bounds => new(Left, Top, Width, Height);

    public void SetLocked(bool locked) => _writeSetting("locked", locked ? "true" : "false");

    /// <summary>没歌隐形时整窗穿透；有歌时开了点击穿透且已锁定才穿透歌词正文（锁钮照常可点）。</summary>
    private bool ClickThroughActive => !_closed && (!_shown || (_clickThrough && _locked));

    private void OpenMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem(_clickThrough ? "关闭点击穿透" : "开启点击穿透",
            () => _writeSetting("clickThrough", _clickThrough ? "false" : "true")));
        menu.Items.Add(MenuItem(_locked ? "解锁位置" : "锁定位置", () => _writeSetting("locked", _locked ? "false" : "true")));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("退出", () => _writeSetting("enabled", "false")));
        menu.PlacementTarget = this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void UpdateLockVisual()
    {
        // 与频谱/时钟一致：已锁定时显示解锁图标（点我解锁），未锁定时显示上锁图标（点我锁定）。
        _lockGlyph.Text = _locked ? "\uE785" : "\uE72E";
        _lockButton.ToolTip = _locked ? "解锁位置" : "锁定位置";
    }

    private void SetLockButtonVisible(bool visible)
    {
        if (visible == _lockButtonVisible) return;
        _lockButtonVisible = visible;
        _lockButton.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(visible ? 0.88 : 0, TimeSpan.FromMilliseconds(160)));
    }

    /// <summary>贴屏幕顶时把锁钮挪到底部正中，平时放顶部正中。</summary>
    private void UpdateButtonEdge()
    {
        var area = SystemParameters.WorkArea;
        var roomAbove = Math.Max(0, Top - area.Top);
        var roomBelow = Math.Max(0, area.Bottom - (Top + Height));
        var bottom = roomAbove < 42 && roomBelow > roomAbove;

        if (bottom == _buttonAtBottom) return;
        _buttonAtBottom = bottom;
        _lockButton.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        _lockButton.Margin = bottom ? new Thickness(0, 0, 0, 6) : new Thickness(0, 6, 0, 0);
    }

    /// <summary>
    /// 穿透轮询回调：没歌时整窗全透；有歌时鼠标只要划过面板就让锁钮浮现，
    /// 但只有真压到锁钮上才返回 true 放行点击，歌词正文区域依旧穿透到桌面。
    /// </summary>
    private bool HitTestLockButton(Point local)
    {
        if (!_shown)
        {
            SetLockButtonVisible(false);
            return false;
        }

        var inPanel = local.X >= 0 && local.X <= ActualWidth && local.Y >= 0 && local.Y <= ActualHeight;
        SetLockButtonVisible(inPanel);

        var origin = _lockButton.TranslatePoint(new Point(0, 0), this);
        return new Rect(origin, _lockButton.RenderSize).Contains(local);
    }

    private static TextBlock SubText(double size, double opacity, FontWeight? weight = null, Brush? brush = null) => new()
    {
        Width = PanelWidth,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
        FontFamily = LyricsFont,
        FontSize = size,
        FontWeight = weight ?? FontWeights.Normal,
        Foreground = brush ?? Brushes.White,
        Opacity = opacity,
        IsHitTestVisible = false
    };

    /// <summary>宿主喊的重摆：锁定、置顶、副行开关都跟设置同步；副行改了就地重摆，不用重建行。</summary>
    public void ApplyConfig(bool locked, bool topmost, bool translation, bool romanization, bool background,
        bool autoInverse, bool clickThrough, bool pinToDesktop = false)
    {
        if (_closed) return;

        _pinToDesktop = pinToDesktop;
        var effectiveTopmost = !pinToDesktop && topmost;

        _locked = locked;
        _clickThrough = clickThrough;
        UpdateLockVisual();
        _viewport.IsHitTestVisible = !ClickThroughActive;
        if (!ClickThroughActive && !IsMouseOver) SetLockButtonVisible(false);

        if (Topmost != effectiveTopmost) Topmost = effectiveTopmost;
        _applyDesktopPin?.Invoke();

        var subtitlesChanged = translation != _showTranslation ||
                               romanization != _showRomanization ||
                               background != _showBackground;
        var inverseChanged = autoInverse != _autoInverse;

        if (!subtitlesChanged && !inverseChanged)
        {
            if (autoInverse) _toneWatcher.Refresh();
            return;
        }

        _showTranslation = translation;
        _showRomanization = romanization;
        _showBackground = background;
        _autoInverse = autoInverse;

        if (inverseChanged)
        {
            _toneWatcher.SetEnabled(autoInverse);
            if (!autoInverse) ApplyTone(true);
        }
        else if (autoInverse)
        {
            _toneWatcher.Refresh();
        }

        if (subtitlesChanged) UpdateSubtitles(_activeIndex);
    }

    /// <summary>取面板里每行文字之间的空带。取窗外两侧会把旁边亮着的菜单、窗口也算进来，字色就会判反。</summary>
    private IReadOnlyList<Int32Rect> ToneRegions()
    {
        var bounds = AdaptiveLyricsTone.PhysicalBounds(this);
        if (bounds.Width <= 0) return [];

        var dpi = VisualTreeHelper.GetDpi(this);
        var inset = Math.Max(4, (int)Math.Round(14 * dpi.DpiScaleX));
        var width = bounds.Width - inset * 2;
        var bandHeight = Math.Max(4, (int)Math.Round(10 * dpi.DpiScaleY));
        if (width <= 0 || bandHeight <= 0) return [];

        var regions = new List<Int32Rect>(_lines.Count);
        var scroll = _scroll.Y;

        foreach (var view in _lines)
        {
            var rowTop = Canvas.GetTop(view.Root);
            if (double.IsNaN(rowTop)) continue;

            // 取行槽最底下 12dp 的空带，避开主字和译文/罗马音，只采背景像素。
            var contentTop = rowTop + _slot - 12;
            var top = bounds.Y + (int)Math.Round((contentTop + scroll) * dpi.DpiScaleY);

            if (top < bounds.Y + bandHeight || top + bandHeight > bounds.Y + bounds.Height) continue;

            regions.Add(new Int32Rect(bounds.X + inset, top, width, bandHeight));
            if (regions.Count >= 4) break;
        }

        if (regions.Count > 0) return regions;

        // 没有行可量时，至少取面板上沿一条空带，别跑回窗外。
        return [new Int32Rect(bounds.X + inset, bounds.Y + bandHeight, width, bandHeight)];
    }

    /// <summary>换一套字色。深底用白字配轻黑影，浅底用高对比墨黑字配柔和白边光晕，防止浅色花壁纸上发灰。</summary>
    private void ApplyTone(bool useLightText)
    {
        var palette = AdaptiveLyricsPalette.For(useLightText);
        _primary = Paint(palette.Text);
        // 浅底反色时未唱字透明度拉高到 0x88，避免灰蒙蒙看不清；同时仍与已唱纯黑有清晰分层。
        _glyphBaseColor = palette.TextWithAlpha(useLightText ? (byte)0x68 : (byte)0x88);
        _sub = Paint(palette.TextWithAlpha(useLightText ? (byte)0xD9 : (byte)0xEB));
        // 浅底直接给逐字层和底行镶一圈高不透明度纯白柔边，压在花壁纸或暗斑上依然轮廓分明。
        _glyphShadow = useLightText
            ? GlyphShadow(palette.Shadow, 0.36)
            : TextHalo(Colors.White, blurRadius: 4.0, opacity: 0.95);
        _baseLineEffect = useLightText ? null : TextHalo(Colors.White, blurRadius: 3.6, opacity: 0.9);
        var subEffect = useLightText
            ? SubOutline(palette.Shadow)
            : TextHalo(Colors.White, blurRadius: 3.4, opacity: 0.95);

        _lockButton.Background = Paint(useLightText
            ? Color.FromArgb(0x70, 0x10, 0x12, 0x1A)
            : Color.FromArgb(0xC8, 0xF5, 0xF7, 0xFC));
        _lockGlyph.Foreground = _primary;

        foreach (var view in _lines)
        {
            view.Base.Foreground = _primary;
            view.Base.Effect = _baseLineEffect;
            view.GlyphLayer.Effect = _glyphShadow;

            foreach (var glyph in view.Glyphs)
                glyph.SetTone(_glyphBaseColor, palette.Text);
        }

        if (_activeRow >= 0 && _activeRow < _lines.Count && _lines[_activeRow].GlyphsBuilt)
            UpdateGlyphs(_lines[_activeRow], _sweepElapsed);

        _background.Foreground = _sub;
        _backgroundDone.Foreground = _primary;
        _backgroundCurrent.Foreground = _primary;
        _translation.Foreground = _sub;
        _romanization.Foreground = _sub;
        _translation.Effect = subEffect;
        _romanization.Effect = subEffect;
        _breathFill.Color = palette.Text;
    }

    /// <summary>无偏移全向柔和描边光晕：浅底反色时给深色字镶一圈白边，彻底解决灰字对比度低的问题。</summary>
    private static DropShadowEffect TextHalo(Color color, double blurRadius, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = color,
            ShadowDepth = 0,
            BlurRadius = blurRadius,
            Opacity = opacity,
            RenderingBias = RenderingBias.Performance
        };

        effect.Freeze();
        return effect;
    }

    /// <summary>当前行逐字层的极轻投影：直接作用在每个字的实际位置上，跳起来不会留下原位重影。</summary>
    private static DropShadowEffect GlyphShadow(Color color, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = color,
            Direction = 270,
            ShadowDepth = 0.8,
            BlurRadius = 2.6,
            Opacity = opacity,
            RenderingBias = RenderingBias.Performance
        };

        effect.Freeze();
        return effect;
    }

    /// <summary>副行描一圈反色边：深字配白边，白字配黑边，压在花背景上也有轮廓。</summary>
    private static DropShadowEffect SubOutline(Color color)
    {
        var effect = new DropShadowEffect
        {
            Color = color,
            ShadowDepth = 0,
            BlurRadius = SubOutlineBlur,
            Opacity = 0.9,
            RenderingBias = RenderingBias.Quality
        };

        effect.Freeze();
        return effect;
    }

    private static Brush Paint(Color color) => Frozen(new SolidColorBrush(color));

    /// <summary>
    /// 每帧的歌词状态。窗口只做三件事：没歌就收、换行就转场、
    /// 同一行内盯一眼时间有没有漂（暂停、拖动、倍速都会漂），漂了就重新提交扫描。
    /// </summary>
    public void Render(LyricsPanelFrame frame)
    {
        if (_closed) return;

        if (!frame.HasTrack || frame.Document is null || frame.Document.Lines.Count == 0)
        {
            HidePanel();
            return;
        }

        if (!ReferenceEquals(frame.Document, _document)) Rebuild(frame.Document);

        if (!_shown) ShowPanel();

        var index = frame.LineIndex;
        var gap = TryGetGapRange(frame, out var gapStart, out var gapEnd, out var collapsing);
        var row = ActiveRow(index);

        if (row != _activeRow || gap != _gap || collapsing != _gapCollapsing)
        {
            AnimateTo(row, index, frame.Elapsed, gap, collapsing);
            _activeRow = row;
            _activeIndex = index;
            _gap = gap;
            _gapCollapsing = collapsing;
            if (gap) UpdateBreathing(frame.Position, gapStart, gapEnd);
            StepScrollSpring();
            return;
        }

        StepScrollSpring();
        if (gap) UpdateBreathing(frame.Position, gapStart, gapEnd);
        UpdatePreFocus(frame, row, gap);

        if (gap || collapsing)
        {
            FreezeSweep(frame.Elapsed);
            return;
        }

        if (frame.Playing)
        {
            if (_sweepFrozen || _sweepIndex != row || Math.Abs(_sweepElapsed - frame.Elapsed) > 0.35)
            {
                _sweepFrozen = false;
                CommitSweep(row, frame.Elapsed);
                return;
            }

            _sweepElapsed = frame.Elapsed;
            if (row >= 0) UpdateGlyphs(_lines[row], frame.Elapsed);
            return;
        }

        if (!_sweepFrozen || Math.Abs(_sweepElapsed - frame.Elapsed) > 0.2) FreezeSweep(frame.Elapsed);
    }

    // —— 排版与转场 ——

    /// <summary>换一份词：旧行全拆，按行重建，然后一次性跳到当前行（这里不演转场）。</summary>
    private void Rebuild(LyricDocument document)
    {
        StopSweep();

        _canvas.Children.Clear();
        _lines.Clear();
        _lyricRows.Clear();

        _document = document;
        _activeIndex = -2;
        _activeRow = -2;
        _sweepIndex = -2;
        _sweepFrozen = false;
        _gap = false;
        _gapCollapsing = false;
        _scrollVelocity = 0;
        _lastSpringTick = 0;
        _translation.Text = string.Empty;
        _romanization.Text = string.Empty;
        _slot = document.Lines.Any(line => line.Background is { Text.Length: > 0 }) ? EchoSlot : BaseSlot;
        HideSubtitles();

        for (var i = 0; i < document.Lines.Count; i++)
        {
            var view = CreateLine(document.Lines[i]);
            AddRow(view);
            _lyricRows.Add(_lines.Count - 1);
        }

        // 间奏的呼吸行只在渲染层插进来，排版时和普通歌词行一样占一个槽位。
        _gapInsertRow = -1;
        _dots.Visibility = Visibility.Collapsed;
        _dots.Opacity = 0;
        Canvas.SetTop(_dots, 0);
        _canvas.Children.Add(_dots);

        // 副行摆最后：只贴当前句，压在所有行上面，别被下一行切掉。
        _echoLayer.Visibility = Visibility.Collapsed;
        _echoLayer.Opacity = 0;
        _echoShown = false;
        _echoText = string.Empty;
        _canvas.Children.Add(_echoLayer);
        _canvas.Children.Add(_translation);
        _canvas.Children.Add(_romanization);

        _canvas.Height = _lines.Count * _slot + PanelHeight;
    }

    private void AddRow(LineView view)
    {
        Canvas.SetTop(view.Root, _lines.Count * _slot);
        _canvas.Children.Add(view.Root);
        _lines.Add(view);
    }

    private LineView CreateLine(LyricLine line)
    {
        // 非当前行只用这一层底字，明暗层次直接交给 Root.Opacity，不再叠多余的静态影子或已唱层。
        var baseText = NewText(string.Empty, _primary);
        baseText.Effect = _baseLineEffect;

        var root = new Grid
        {
            Width = PanelWidth,
            Height = TextHeight,
            RenderTransformOrigin = new Point(0.5, 0.5),
            IsHitTestVisible = false
        };
        root.Children.Add(baseText);

        var scale = new ScaleTransform(1, 1);
        root.RenderTransform = scale;

        var blur = new BlurEffect { Radius = 0, RenderingBias = RenderingBias.Performance };
        root.Effect = blur;

        var glyphLayer = new Canvas
        {
            Width = PanelWidth,
            Height = TextHeight,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Effect = _glyphShadow
        };
        root.Children.Add(glyphLayer);

        // 逐字块等这一行快唱到时再建，切歌词源不会一次造几百个控件卡住主线程。
        var glyphs = new List<GlyphView>();

        return new LineView(line, root, baseText, scale, blur, glyphLayer, glyphs);
    }

    /// <summary>
    /// 真正靠近可视区时才把整行字填进去。切歌词源只摆空壳，
    /// 不再为四十几行同时做文字排版。
    /// </summary>
    private static void EnsureText(LineView view)
    {
        if (view.TextReady) return;

        view.TextReady = true;
        view.Base.Text = view.Source.Text;
    }

    private void EnsureTextWindow(int row)
    {
        if (_lines.Count == 0) return;

        // 前奏还没有当前行，先把开头几行填出来，别让面板空着。
        var from = row < 0 ? 0 : Math.Max(0, row - 3);
        var to = row < 0 ? Math.Min(_lines.Count - 1, 7) : Math.Min(_lines.Count - 1, row + 7);
        for (var i = from; i <= to; i++) EnsureText(_lines[i]);
    }

    private static TextBlock NewText(string text, Brush brush)
    {
        var block = new TextBlock
        {
            Width = PanelWidth,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = LyricsFont,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = brush,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        block.Inlines.Add(new Run(text));

        return block;
    }

    /// <summary>
    /// 把一行拆成逐字块。每个块有自己的位移、缩放和擦亮渐变，
    /// 底字层只留着量格，不再参与逐字动画。
    /// </summary>
    private List<GlyphView> BuildGlyphs(LyricLine line, TextBlock measure, Canvas layer)
    {
        var glyphs = new List<GlyphView>();
        var text = line.Text;
        var rects = Rects(measure, text);
        var baseColor = _glyphBaseColor;
        var primaryColor = ((SolidColorBrush)_primary).Color;

        var words = line.Words;

        if (words.Count == 0)
        {
            return glyphs;
        }

        var cursor = 0;
        var covered = new bool[text.Length];

        foreach (var word in words)
        {
            if (string.IsNullOrEmpty(word.Text)) continue;

            var (first, last) = Chars(text, word, cursor);
            cursor = Math.Max(cursor, last + 1);

            if (first < 0 || first >= rects.Length || rects[first].IsEmpty)
                continue;

            for (var c = first; c <= Math.Min(last, text.Length - 1); c++)
                covered[c] = true;

            var parts = IsCjk(word.Text) && word.Text.Length > 1
                ? word.Text.Select(character => character.ToString()).ToArray()
                : [word.Text];
            var segment = Math.Max(0.001, (word.End - word.Start) / parts.Length);

            for (var i = 0; i < parts.Length; i++)
            {
                var index = Math.Min(first + i, rects.Length - 1);
                var left = rects[index].IsEmpty ? rects[first].X : rects[index].X;
                var width = Math.Max(1, TextWidth(measure, parts[i], FontWeights.SemiBold) + 0.5);
                var start = word.Start + segment * i;
                var end = Math.Min(word.End, start + segment);

                glyphs.Add(CreateGlyph(parts[i], left, width, start, end, IsLatin(parts[i]), layer,
                    baseColor, primaryColor));
            }
        }

        // 逐字表偶尔漏掉行尾标点，跟着最后一个字的结束时间走，别在句首抢先亮。
        var tailTime = glyphs.Count > 0 ? glyphs[^1].End : line.End;
        for (var i = 0; i < text.Length; i++)
        {
            if (covered[i] || char.IsWhiteSpace(text[i]) || rects[i].IsEmpty) continue;

            var width = Math.Max(1, TextWidth(measure, text[i].ToString(), FontWeights.SemiBold) + 0.5);
            glyphs.Add(CreateGlyph(text[i].ToString(), rects[i].X, width, Math.Max(line.Start, tailTime - 0.08),
                Math.Max(line.Start + 0.08, tailTime), false, layer, baseColor, primaryColor));
        }

        // 位置量不出来时至少留一整行，别让当前行直接空掉。
        if (glyphs.Count == 0 && text.Length > 0)
        {
            var width = Math.Max(1, TextWidth(measure, text, FontWeights.SemiBold) + 0.5);
            var left = Math.Max(0, (PanelWidth - width) / 2);
            glyphs.Add(CreateGlyph(text, left, width, line.Start, line.End, false, layer,
                baseColor, primaryColor));
        }

        return glyphs;
    }

    private GlyphView CreateGlyph(string text, double left, double width, double start, double end, bool latin,
        Canvas layer, Color baseColor, Color primaryColor)
    {
        var cell = new Grid
        {
            Width = width,
            Height = TextHeight,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.8)
        };

        var glow = GlyphText(text, width, new SolidColorBrush(primaryColor));
        glow.Opacity = 0;
        if (latin && end - start > 1)
            glow.Effect = GlyphGlow;
        else
            glow.Visibility = Visibility.Collapsed;

        var baseText = GlyphText(text, width, new SolidColorBrush(baseColor));
        var sung = GlyphText(text, width, Brushes.Transparent);

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        var head = new GradientStop(primaryColor, 0);
        var edge = new GradientStop(primaryColor, 0);
        var tail = new GradientStop(Colors.Transparent, 0);
        brush.GradientStops.Add(head);
        brush.GradientStops.Add(edge);
        brush.GradientStops.Add(tail);
        sung.Foreground = brush;

        cell.Children.Add(glow);
        cell.Children.Add(baseText);
        cell.Children.Add(sung);

        Canvas.SetLeft(cell, left);
        Canvas.SetTop(cell, 0);
        layer.Children.Add(cell);

        var move = new TranslateTransform(0, 0);
        var scale = new ScaleTransform(1, 1);
        var transform = new TransformGroup();
        transform.Children.Add(scale);
        transform.Children.Add(move);
        cell.RenderTransform = transform;

        return new GlyphView(text, start, end, latin, width, cell, baseText, glow, sung, brush, head, edge, tail, move, scale);
    }

    private static TextBlock GlyphText(string text, double width, Brush brush) => new()
    {
        Text = text,
        Width = width,
        TextAlignment = TextAlignment.Left,
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.None,
        FontFamily = LyricsFont,
        FontSize = 17,
        FontWeight = FontWeights.SemiBold,
        Foreground = brush,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    private static bool IsLatin(string text) =>
        text.Any(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z');

    private static bool IsCjk(string text) =>
        text.Any(character => character is >= '\u2E80' and <= '\u9FFF' or >= '\u3040' and <= '\u30FF');

    /// <summary>当前帧该亮哪一条歌词行。间奏不再插行，画面还是停在这一句上。</summary>
    private int ActiveRow(int lineIndex)
    {
        return lineIndex >= 0 && lineIndex < _lyricRows.Count ? _lyricRows[lineIndex] : -1;
    }

    /// <summary>
    /// 滚到某一行：让它的中心落在锚点上。
    /// 前奏和间奏收行窗口直接锚定即将开唱的下一行，避免收行时往回抽一下。
    /// </summary>
    private double ScrollTarget(int row, bool gap, bool collapsing)
    {
        if (row < 0) return PanelHeight * ActiveAnchor - TextHeight / 2;

        var focus = (gap || collapsing) && row + 1 < _lines.Count ? row + 1 : row;
        return PanelHeight * ActiveAnchor - (focus * _slot + TextHeight / 2);
    }

    private void AnimateTo(int row, int lineIndex, double elapsed, bool gap, bool collapsing)
    {
        EnsureTextWindow(row);

        var focus = row < 0 ? 0 : (gap || collapsing) && row + 1 < _lines.Count ? row + 1 : row;
        var jump = _activeRow == -2;
        _preFocusRow = -1;

        if (gap && !_gap) EnterGapLayout(row);
        else if (!gap && _gap) ExitGapLayout();

        AnimateScroll(ScrollTarget(row, gap, collapsing), jump);

        for (var i = 0; i < _lines.Count; i++)
        {
            var view = _lines[i];
            var active = i == row && !gap && !collapsing;

            // 空壳行还没填字，也不在画面里，不用陪跑动画。
            if (!view.TextReady && !active) continue;

            var distance = Math.Abs(i - focus) + (row < 0 && gap ? 1 : 0);
            var targetOpacity = active ? 1.0 : Tier(distance);
            var exiting = i == _activeRow && !active;
            var blurTarget = active ? 0 : exiting ? 1.0 : distance switch
            {
                1 => 0,
                2 => 1.4,
                _ => 2.2
            };

            // 远处的行没必要陪着演，直接落值；动过的和要动的才走动画。
            var near = active || i == _activeRow ||
                       Math.Abs(i - focus) <= 2 || Math.Abs(i - _activeRow) <= 2;

            AnimateOpacity(view.Root, targetOpacity, near);
            AnimateScale(view.Scale, active ? ActiveScale : 1.0);
            AnimateBlur(view.Blur, blurTarget);

            if (active)
                ShowGlyphLine(view, row < 0 ? 0 : elapsed);
            else
                HideGlyphLine(view);
        }

        UpdateSubtitles(gap || collapsing ? -1 : lineIndex);
        PrewarmNextGlyphs(row);

        if (gap || collapsing || row < 0)
        {
            StopSweep();
            return;
        }

        CommitSweep(row, elapsed);
    }

    /// <summary>非当前行的淡出档位：越远越淡，但别淡到看不见。</summary>
    private static double Tier(int distance) => distance switch
    {
        1 => 0.5,
        2 => 0.32,
        _ => 0.17
    };

    private void AnimateScroll(double target, bool jump)
    {
        _scrollTarget = target;

        if (jump || Math.Abs(_scrollY - target) < 0.5)
        {
            _scrollY = target;
            _scrollVelocity = 0;
            _scroll.Y = target;
            _lastSpringTick = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// 连续物理弹簧推进滚动位置。切行、拖进度、进出间奏都继承当前速度，
    /// 不像 WPF 动画那样每次打断都从零速重起。
    /// </summary>
    private void StepScrollSpring()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _lastSpringTick == 0 ? 1.0 / 60.0 : (now - _lastSpringTick) / (double)Stopwatch.Frequency;
        _lastSpringTick = now;

        var displacement = _scrollY - _scrollTarget;
        if (Math.Abs(displacement) < 0.08 && Math.Abs(_scrollVelocity) < 0.5)
        {
            if (_scrollY != _scrollTarget)
            {
                _scrollY = _scrollTarget;
                _scrollVelocity = 0;
                _scroll.Y = _scrollY;
            }

            return;
        }

        dt = Math.Clamp(dt, 0.001, 0.05);

        const double frequency = 10.5;
        const double damping = 0.92 * frequency;
        var omega = Math.Sqrt(frequency * frequency - damping * damping);
        var decay = Math.Exp(-damping * dt);
        var cos = Math.Cos(omega * dt);
        var sin = Math.Sin(omega * dt);

        var nextDisplacement = decay * (displacement * cos + ((_scrollVelocity + damping * displacement) / omega) * sin);
        var nextVelocity = decay * (_scrollVelocity * cos - ((damping * _scrollVelocity + frequency * frequency * displacement) / omega) * sin);

        _scrollY = _scrollTarget + nextDisplacement;
        _scrollVelocity = nextVelocity;
        _scroll.Y = _scrollY;
    }

    private static void AnimateOpacity(UIElement element, double target, bool animate)
    {
        if (!animate)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = target;
            return;
        }

        var from = element.Opacity;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = target;

        if (Math.Abs(from - target) < 0.01) return;

        element.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    private static void AnimateScale(ScaleTransform scale, double target)
    {
        var fromX = scale.ScaleX;
        var fromY = scale.ScaleY;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        scale.ScaleX = target;
        scale.ScaleY = target;

        if (Math.Abs(fromX - target) < 0.02) return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(280);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(fromX, target, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(fromY, target, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
    }

    private static void AnimateBlur(BlurEffect blur, double target)
    {
        if (Math.Abs(blur.Radius - target) < 0.05) return;

        var from = blur.Radius;
        blur.BeginAnimation(BlurEffect.RadiusProperty, null);
        blur.Radius = target;

        if (Math.Abs(from - target) < 0.05) return;

        blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    /// <summary>当前行有真实逐字时间时切到逐字视图；纯逐行歌词直接整行高亮，不伪造逐字。</summary>
    private void ShowGlyphLine(LineView view, double lineElapsed)
    {
        EnsureText(view);
        if (view.Source.Words.Count == 0)
        {
            view.GlyphLayer.Visibility = Visibility.Collapsed;
            view.Base.Opacity = 1;
            return;
        }

        EnsureGlyphs(view);
        view.GlyphLayer.Visibility = Visibility.Visible;
        view.Base.Opacity = 0;
        UpdateGlyphs(view, lineElapsed);
    }

    private void EnsureGlyphs(LineView view)
    {
        EnsureText(view);
        if (view.GlyphsBuilt || view.Source.Words.Count == 0) return;

        // 底字必须先量过一次，Rects 才拿得到每个字的坐标。
        view.Base.Measure(new Size(PanelWidth, TextHeight));
        view.Base.Arrange(new Rect(0, 0, PanelWidth, TextHeight));
        view.Base.UpdateLayout();

        view.GlyphLayer.Children.Clear();
        view.Glyphs.AddRange(BuildGlyphs(view.Source, view.Base, view.GlyphLayer));
        view.GlyphsBuilt = true;
    }

    /// <summary>趁空闲提前把下一行的逐字块造好，真正切行那一帧不再触发同步布局。</summary>
    private void PrewarmNextGlyphs(int row)
    {
        var next = row + 1;
        if (next < 0 || next >= _lines.Count) return;

        var doc = _document;
        var view = _lines[next];
        if (view.GlyphsBuilt || view.Source.Words.Count == 0) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_closed || !ReferenceEquals(_document, doc) || view.GlyphsBuilt) return;
            EnsureGlyphs(view);
        }));
    }

    /// <summary>离开当前行，逐字视图收起来，交回整行底字。</summary>
    private static void HideGlyphLine(LineView view)
    {
        view.GlyphLayer.Visibility = Visibility.Collapsed;
        view.Base.Opacity = 1;
    }

    private static void UpdateGlyphs(LineView view, double lineElapsed)
    {
        foreach (var glyph in view.Glyphs)
            UpdateGlyph(glyph, lineElapsed, view.Source.Start);
    }

    /// <summary>
    /// 一个字在句内的这一刻应该是什么样：擦到哪、抬多高、缩放多少、光晕多亮。
    /// 直接按时间算，不排 WPF 动画；暂停、拖动、倍速都能立刻对上。
    /// </summary>
    private static void UpdateGlyph(GlyphView glyph, double lineElapsed, double lineStart)
    {
        var local = lineElapsed - (glyph.Start - lineStart);
        var duration = Math.Max(0.001, glyph.End - glyph.Start);
        var progress = Math.Clamp(local / duration, 0, 1);
        SetWipe(glyph, progress);

        if (local <= 0)
        {
            glyph.Move.Y = 0;
            glyph.Scale.ScaleX = glyph.Scale.ScaleY = 1;
            glyph.Glow.Opacity = 0;
            return;
        }

        // 所有字统一走欠阻尼弹簧向上轻抬，节奏利落、带一点柔和回弹。
        var t = Math.Min(local, 1.2);
        var rise = 1 - SpringPosition(t);
        glyph.Move.Y = -3.2 * rise;

        var emphasis = glyph.Latin ? Math.Clamp(duration - 1, 0, 1) : 0;
        var scale = 1 + 0.08 * emphasis * Math.Clamp(rise, 0, 1.15);
        glyph.Scale.ScaleX = glyph.Scale.ScaleY = scale;

        if (!glyph.Latin || duration <= 1)
        {
            glyph.Glow.Opacity = 0;
            return;
        }

        var glowMax = 0.45 * Math.Clamp((duration - 1) / 0.5, 0, 1);
        var phase = Math.Clamp(local / (duration * 1.35), 0, 1);
        glyph.Glow.Opacity = glowMax * Math.Sin(Math.PI * phase);
    }

    private static double SpringPosition(double seconds)
    {
        const double frequency = 13.0;
        const double damping = 7.5;
        var omega = Math.Sqrt(frequency * frequency - damping * damping);
        var decay = Math.Exp(-damping * seconds);
        return decay * (damping / omega * Math.Sin(omega * seconds) + Math.Cos(omega * seconds));
    }

    /// <summary>卡拉 OK 擦亮。白光前面留 30px 羽化，扫过去不会是一条硬边。</summary>
    private static void SetWipe(GlyphView glyph, double progress)
    {
        var feather = Math.Min(0.45, 30 / Math.Max(1, glyph.Width));

        if (progress >= 0.999)
        {
            glyph.Head.Offset = 0;
            glyph.Edge.Offset = 1;
            glyph.Tail.Offset = 1;
            glyph.Edge.Color = glyph.PrimaryColor;
            glyph.Tail.Color = glyph.PrimaryColor;
            return;
        }

        glyph.Head.Offset = 0;
        glyph.Edge.Offset = Math.Max(0, progress - feather);
        glyph.Tail.Offset = Math.Min(1, progress);
        glyph.Edge.Color = glyph.PrimaryColor;
        glyph.Tail.Color = Colors.Transparent;
    }

    /// <summary>
    /// 副行按开关摆：和声贴主行、译文随后、罗马音垫底，有哪几样就占几格。
    /// 只有当前句带副行，别的行没有，所以它们跟着当前行的滚动直接落位。
    /// </summary>
    private void UpdateSubtitles(int lineIndex)
    {
        if (_document is null || lineIndex < 0 || lineIndex >= _document.Lines.Count)
        {
            HideSubtitles();
            return;
        }

        var row = _lyricRows[lineIndex];
        var line = _document.Lines[lineIndex];

        var background = _showBackground && line.Background is { Text.Length: > 0 } echo ? echo : null;
        var translation = _showTranslation && !string.IsNullOrWhiteSpace(line.Translation) ? line.Translation : null;
        var romanization = _showRomanization && !string.IsNullOrWhiteSpace(line.Romanization) ? line.Romanization : null;

        var subRow = 0;

        if (background is not null)
        {
            ShowBackground(background, row, subRow);
            subRow++;
        }
        else
        {
            HideBackground();
        }

        SetSub(_translation, translation, row, subRow);
        if (translation is not null) subRow++;

        SetSub(_romanization, romanization, row, subRow);
    }

    private void ShowBackground(LyricBackground echo, int visualRow, int row)
    {
        var top = visualRow * _slot + SubTop;
        Canvas.SetTop(_echoLayer, top);
        foreach (var block in new[] { _background, _backgroundDone, _backgroundCurrent })
        {
            SetEchoText(block, echo.Text);
            Canvas.SetTop(block, row * SubStep);
        }

        var changed = !_echoShown || _echoText != echo.Text;
        _echoText = echo.Text;

        if (!changed)
        {
            _echoLayer.Visibility = Visibility.Visible;
            return;
        }

        _echoEpoch++;
        _echoShown = true;
        _echoLayer.Visibility = Visibility.Visible;
        _sweepIndex = -2;

        var fromOpacity = _echoLayer.Opacity;
        _echoLayer.BeginAnimation(UIElement.OpacityProperty, null);
        _echoLayer.Opacity = 1;
        _echoLayer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(fromOpacity, 1, TimeSpan.FromMilliseconds(650))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });

        AnimateEchoTransform(6, 0.96, 0, 1, 650);
    }

    private void HideBackground()
    {
        if (!_echoShown) return;

        _echoShown = false;
        var epoch = ++_echoEpoch;
        var fromOpacity = _echoLayer.Opacity;

        _echoLayer.BeginAnimation(UIElement.OpacityProperty, null);
        _echoLayer.Opacity = 0;
        _echoLayer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(fromOpacity, 0, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        });

        AnimateEchoTransform(0, 1, 6, 0.96, 450);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(470) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (epoch == _echoEpoch && !_echoShown) _echoLayer.Visibility = Visibility.Collapsed;
        };
        timer.Start();
    }

    private void AnimateEchoTransform(double fromMove, double fromScale, double toMove, double toScale,
        double milliseconds)
    {
        _echoMove.BeginAnimation(TranslateTransform.YProperty, null);
        _echoMove.Y = toMove;
        _echoMove.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(fromMove, toMove, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });

        _echoScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _echoScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _echoScale.ScaleX = _echoScale.ScaleY = toScale;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _echoScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(fromScale, toScale, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
        _echoScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(fromScale, toScale, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
    }

    private static void SetEchoText(TextBlock block, string text)
    {
        if (block.Inlines.Count == 1 && block.Inlines.FirstInline is Run run && run.Text == text) return;

        block.Inlines.Clear();
        block.Inlines.Add(new Run(text));
    }

    private void SetSub(TextBlock block, string? text, int visualRow, int row)
    {
        if (text is null)
        {
            Hide(block);
            return;
        }

        block.Text = text;
        Canvas.SetTop(block, visualRow * _slot + SubTop + row * SubStep);
        block.BeginAnimation(UIElement.OpacityProperty, null);
        block.Opacity = block == _romanization ? RomanizationOpacity : TranslationOpacity;
    }

    /// <summary>
    /// 藏副行。一定要先把动画摘掉再改 Opacity：上一句的淡入动画带着 HoldEnd，
    /// 直接在底下改值改不动，旧译文就会赖在原地不走。
    /// </summary>
    private void HideSubtitles()
    {
        Hide(_translation);
        Hide(_romanization);
        HideBackground();
    }

    private static void Hide(TextBlock block)
    {
        block.BeginAnimation(UIElement.OpacityProperty, null);
        block.Opacity = 0;
    }

    // —— 逐字扫描 ——

    /// <summary>
    /// 当前行交给逐字视图直接画；Storyboard 只负责和声那一层裁剪。
    /// </summary>
    private void CommitSweep(int index, double elapsed)
    {
        if (index < 0 || index >= _lines.Count) return;

        if (_sweepIndex == index && !_sweepFrozen)
        {
            _sweepElapsed = elapsed;
            return;
        }

        var view = _lines[index];

        StopSweep();
        ShowGlyphLine(view, elapsed);

        var storyboard = new Storyboard { BeginTime = TimeSpan.FromSeconds(-Math.Max(0, elapsed)) };

        if (_echoShown && view.Source.Background is { } echo)
            AddSweep(storyboard, _background, _backgroundDone, _backgroundCurrent, echo.Text, echo.Words,
                view.Source.Start, FontWeights.Normal, elapsed);

        if (storyboard.Children.Count > 0) storyboard.Begin(this, true);

        _sweep = storyboard.Children.Count > 0 ? storyboard : null;
        _sweepIndex = index;
        _sweepElapsed = elapsed;
        _sweepFrozen = false;
    }

    /// <summary>
    /// 和声那层的裁剪：唱过的层在词与词之间跳着补白，当前词从左缘慢慢填满。
    /// 主行已经交给逐字视图，这里不再管上浮和挖洞。
    /// </summary>
    private void AddSweep(Storyboard storyboard, TextBlock baseText, TextBlock done, TextBlock current,
        string text, IReadOnlyList<LyricWord> words, double lineStart, FontWeight weight, double elapsed)
    {
        baseText.UpdateLayout();

        done.Clip = new RectangleGeometry(new Rect(0, 0, 0, 0));
        current.Clip = new RectangleGeometry(new Rect(0, 0, 0, 0));

        if (words.Count == 0)
        {
            done.Clip = null;
            return;
        }

        var rects = Rects(baseText, text);
        var height = current.ActualHeight;

        if (rects.Length == 0 || height <= 0)
        {
            done.Clip = null;
            return;
        }

        var (left, right) = Span(baseText, current, text, weight, rects);
        var plan = SweepWords(text, words, rects, left, right, lineStart);
        var total = Math.Max(0.4, plan[^1].End - lineStart + 0.3);

        var doneKeys = new RectAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(total) };
        var currentKeys = new RectAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(total) };

        foreach (var word in plan)
        {
            var start = Math.Max(0, word.Start - lineStart);
            var end = Math.Max(start + 0.001, word.End - lineStart);
            var width = Math.Max(0, word.Right - word.Left);
            var wordRect = new Rect(word.Left, 0, width, height);

            doneKeys.KeyFrames.Add(new DiscreteRectKeyFrame(
                new Rect(left, 0, Math.Max(0, word.Left - left), height), KeyAt(start)));
            currentKeys.KeyFrames.Add(new DiscreteRectKeyFrame(
                new Rect(word.Left, 0, 0, height), KeyAt(start)));
            currentKeys.KeyFrames.Add(new LinearRectKeyFrame(wordRect, KeyAt(end)));
        }

        var finish = Math.Max(0, plan[^1].End - lineStart) + 0.002;

        doneKeys.KeyFrames.Add(new DiscreteRectKeyFrame(
            new Rect(left, 0, Math.Max(0, right - left), height), KeyAt(finish)));
        currentKeys.KeyFrames.Add(new DiscreteRectKeyFrame(
            new Rect(right, 0, 0, height), KeyAt(finish)));

        Storyboard.SetTarget(doneKeys, done);
        Storyboard.SetTargetProperty(doneKeys,
            new PropertyPath("(0).(1)", TextBlock.ClipProperty, RectangleGeometry.RectProperty));
        storyboard.Children.Add(doneKeys);

        Storyboard.SetTarget(currentKeys, current);
        Storyboard.SetTargetProperty(currentKeys,
            new PropertyPath("(0).(1)", TextBlock.ClipProperty, RectangleGeometry.RectProperty));
        storyboard.Children.Add(currentKeys);
    }

    private static KeyTime KeyAt(double seconds) => KeyTime.FromTimeSpan(TimeSpan.FromSeconds(Math.Max(0, seconds)));

    /// <summary>一个词在行里的左右界和起止秒，排动画和冻格都按这份来。</summary>
    private readonly record struct SweepWord(double Left, double Right, double Start, double End);

    private static SweepWord[] SweepWords(string text, IReadOnlyList<LyricWord> words, Rect[] rects, double left,
        double right, double lineStart)
    {
        var plan = new SweepWord[words.Count];
        var fromX = left;
        var cursor = 0;

        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var (first, last) = Chars(text, word, cursor);

            var startX = first >= 0 && first < rects.Length && !rects[first].IsEmpty ? rects[first].X : fromX;
            var toX = last + 1 < rects.Length && !rects[last + 1].IsEmpty ? rects[last + 1].X
                : last >= 0 && !rects[last].IsEmpty ? rects[last].X
                : fromX;

            // 逐字表常盖不住行尾的标点和空格，扫到最后一个词时直接推到整行的右缘。
            if (i == words.Count - 1) toX = Math.Max(toX, right);

            plan[i] = new SweepWord(startX, Math.Max(startX, toX), word.Start, word.End);
            fromX = toX;
            cursor = Math.Max(cursor, last + 1);
        }

        return plan;
    }

    /// <summary>某一刻三层字各盖到哪：唱过那层的右缘、当前那层的左右缘。</summary>
    private static (double Done, double CurrentLeft, double CurrentRight) SweepState(SweepWord[] plan, double left,
        double right, double lineStart, double elapsed)
    {
        var done = left;
        var shown = (Left: left, Right: left);

        foreach (var word in plan)
        {
            var start = word.Start - lineStart;
            var end = word.End - lineStart;

            if (elapsed >= end)
            {
                done = word.Left;
                shown = (word.Left, word.Right);
                continue;
            }

            if (elapsed >= start)
            {
                var fraction = (elapsed - start) / Math.Max(0.001, end - start);

                return (word.Left, word.Left, word.Left + (word.Right - word.Left) * fraction);
            }

            break;
        }

        if (elapsed >= (plan[^1].End - lineStart) + 0.002) return (right, right, right);

        return (done, shown.Left, shown.Right);
    }

    /// <summary>
    /// 换行时算出旧行"唱到哪"的裁剪框，等 Storyboard 停下再盖上去。
    /// 不盖的话停表会把裁剪退回零宽，整句变灰 —— 末字偏偏卡在换行那一瞬唱完，就永远看不到它亮。
    /// </summary>
    /// <summary>停止扫描并按当前进度画逐字：暂停时字停在那儿，不会整句突然全亮。</summary>
    private void FreezeSweep(double elapsed)
    {
        if (_sweepIndex < 0 || _sweepIndex >= _lines.Count) return;

        if (_sweepFrozen && Math.Abs(_sweepElapsed - elapsed) < 0.2) return;

        StopSweep();

        var view = _lines[_sweepIndex];
        UpdateGlyphs(view, elapsed);

        if (_echoShown && view.Source.Background is { } echo)
            FreezeLayer(_background, _backgroundDone, _backgroundCurrent, echo.Text, echo.Words, view.Source.Start,
                elapsed, FontWeights.Normal);

        _sweepElapsed = elapsed;
        _sweepFrozen = true;
    }

    private static void FreezeLayer(TextBlock baseText, TextBlock done, TextBlock? current, string text,
        IReadOnlyList<LyricWord> words, double lineStart, double elapsed, FontWeight weight)
    {
        baseText.UpdateLayout();

        if (words.Count == 0)
        {
            done.Clip = null;
            if (current is not null) current.Clip = new RectangleGeometry(new Rect(0, 0, 0, 0));
            return;
        }

        var rects = Rects(baseText, text);
        var height = (current ?? baseText).ActualHeight;
        if (rects.Length == 0 || height <= 0) return;

        var (left, right) = Span(baseText, current ?? baseText, text, weight, rects);
        var plan = SweepWords(text, words, rects, left, right, lineStart);
        var (doneEdge, currentLeft, currentRight) = SweepState(plan, left, right, lineStart, elapsed);

        done.Clip = new RectangleGeometry(new Rect(left, 0, Math.Max(0, doneEdge - left), height));
        if (current is null) return;

        current.Clip = new RectangleGeometry(new Rect(currentLeft, 0, Math.Max(0, currentRight - currentLeft), height));

        if (current.RenderTransform is TranslateTransform move)
        {
            move.BeginAnimation(TranslateTransform.YProperty, null);
            move.Y = 0;
        }
    }

    /// <summary>
    /// 词在行文里占哪几个字。清洗会吃掉空格、注音和标点，词的字数跟行文对不上号，
    /// 按长度硬数会越数越偏；这里从上一个词的位置往后找原文，找不着就退回原处。
    /// </summary>
    private static (int First, int Last) Chars(string text, LyricWord word, int cursor)
    {
        var first = Math.Clamp(cursor, 0, text.Length);

        if (word.Text.Length > 0 && first < text.Length)
        {
            var hit = text.IndexOf(word.Text, first, StringComparison.Ordinal);
            if (hit >= 0) first = hit;
        }

        return (first, Math.Min(first + word.Text.Length, text.Length) - 1);
    }

    /// <summary>
    /// 字的左缘到右缘。逐字量出来的其实是零宽光标位，x 是对的、宽永远是 0，
    /// 行尾最后一个字靠它兜不住，得用整层文字的实际宽度补上右缘。
    /// </summary>
    private static (double Left, double Right) Span(TextBlock baseText, TextBlock scan, string text, FontWeight weight, Rect[] rects)
    {
        var left = double.NaN;
        var right = double.NaN;

        foreach (var rect in rects)
        {
            if (rect.IsEmpty) continue;
            if (double.IsNaN(left)) left = rect.X;
            right = rect.X;
        }

        if (double.IsNaN(left)) return (0, scan.ActualWidth);

        return (left, Math.Max(right, left + TextWidth(baseText, text, weight)));
    }

    /// <summary>整层字排出来有多宽。跟 TextBlock 同字体同字号同字重，DPI 也对齐，量出来能直接用。</summary>
    private static double TextWidth(TextBlock baseText, string text, FontWeight weight)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(baseText.FontFamily, FontStyles.Normal, weight, FontStretches.Normal),
            baseText.FontSize, Brushes.White, VisualTreeHelper.GetDpi(baseText).PixelsPerDip);

        return formatted.WidthIncludingTrailingWhitespace;
    }

    /// <summary>每个字在底字层里占的格子。量出来的宽是零，只借它的 x。</summary>
    private static Rect[] Rects(TextBlock block, string text)
    {
        block.UpdateLayout();

        var rects = new Rect[text.Length];

        if (block.Inlines.FirstInline is Run run)
        {
            var start = run.ContentStart;

            for (var offset = 0; offset < text.Length; offset++)
            {
                var pointer = start.GetPositionAtOffset(offset);
                rects[offset] = pointer?.GetCharacterRect(LogicalDirection.Forward) ?? Rect.Empty;
            }
        }

        return rects;
    }

    private void StopSweep()
    {
        if (_sweep is not null)
        {
            try
            {
                _sweep.Stop(this);
            }
            catch (InvalidOperationException)
            {
                // 动画已经走完了，Stop 没东西可停。
            }
        }

        _sweep = null;
        _sweepFrozen = false;
    }

    // —— 间奏点点 ——

    /// <summary>一排三颗呼吸点，浮在间奏位置，不占歌词行。</summary>
    private (StackPanel Row, Ellipse[] Dots) CreateBreathingDots()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var dots = new Ellipse[3];

        for (var i = 0; i < dots.Length; i++)
        {
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Margin = new Thickness(6, 0, 6, 0),
                Fill = _breathFill,
                Opacity = BreathBase
            };

            dots[i] = dot;
            row.Children.Add(dot);
        }

        return (row, dots);
    }

    private void BuildDots()
    {
        var breath = CreateBreathingDots();
        _gapDots = breath.Dots;
        _dots.Width = PanelWidth;
        _dots.Height = TextHeight;
        _dots.Children.Add(breath.Row);
        _dots.HorizontalAlignment = HorizontalAlignment.Left;
        _dots.VerticalAlignment = VerticalAlignment.Top;
        _dots.RenderTransform = _dotsScale;
        _dots.RenderTransformOrigin = new Point(0.5, 0.5);
        _dots.Margin = new Thickness(0);
        _dots.Opacity = 0;
        _dots.Visibility = Visibility.Collapsed;
        _dots.IsHitTestVisible = false;
    }

    /// <summary>
    /// 间奏开始时在渲染层插一行：点占一个正常槽位，后面的歌词整体下移一行。
    /// 只动 Canvas.Top，不碰 LyricDocument.Lines，也不影响歌词索引。
    /// </summary>
    private void EnterGapLayout(int row)
    {
        var insert = row < 0 ? 0 : row + 1;
        insert = Math.Clamp(insert, 0, _lines.Count);

        _gapInsertRow = insert;
        for (var i = insert; i < _lines.Count; i++)
            SetRowTop(_lines[i], (i + 1) * _slot, true, TimeSpan.FromMilliseconds(340));

        Canvas.SetTop(_dots, insert * _slot);
        _dots.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 间奏提前 0.5s 收行：此时点点已经弹收淡出，后面的歌词整体上移一格落回锚点，
    /// 等人声开口直接放大开唱。
    /// </summary>
    private void ExitGapLayout()
    {
        var insert = _gapInsertRow;
        if (insert < 0) return;

        for (var i = insert; i < _lines.Count; i++)
            SetRowTop(_lines[i], i * _slot, true, TimeSpan.FromMilliseconds(360));

        Canvas.SetTop(_dots, 0);
        _dots.Visibility = Visibility.Collapsed;
        _dots.Opacity = 0;
        _dotsScale.ScaleX = _dotsScale.ScaleY = 1;
        _gapInsertRow = -1;
    }

    private static void SetRowTop(LineView view, double top, bool animate, TimeSpan? duration = null)
    {
        var root = view.Root;
        var from = Canvas.GetTop(root);

        Canvas.SetTop(root, top);
        root.BeginAnimation(Canvas.TopProperty, null);

        if (!animate || double.IsNaN(from) || Math.Abs(from - top) < 0.1) return;

        root.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(from, top, duration ?? TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void UpdatePreFocus(LyricsPanelFrame frame, int row, bool gap)
    {
        var next = row + 1;
        if (gap || next < 0 || next >= _lines.Count || _document is null)
        {
            ResetPreFocus();
            return;
        }

        var lead = _document.Lines[next].Start - frame.Position;
        if (lead > 0 && lead <= 0.18)
        {
            if (_preFocusRow == next) return;
            ResetPreFocus();
            _preFocusRow = next;
            AnimateScale(_lines[next].Scale, 1.05);
            return;
        }

        ResetPreFocus();
    }

    private void ResetPreFocus()
    {
        if (_preFocusRow >= 0 && _preFocusRow < _lines.Count && _preFocusRow != _activeRow)
            AnimateScale(_lines[_preFocusRow].Scale, 1.0);

        _preFocusRow = -1;
    }

    /// <summary>
    /// 完整对齐 am-lyrics 的三段式间奏动效：
    /// 1. [0, exitStart]：前 0.16s 淡入、0.4s 指数弹进呼吸，三颗点平分 exitStart 依次点亮，
    ///    呼吸相位反推对齐到 exitStart 恰好落在波谷 0.85；
    /// 2. [exitStart, exitStart + 0.35s]：亮满瞬间立刻从 0.85 弹大到 1.20 再缩成 0 淡出；
    /// 3. 最后 0.50s 交给 ExitGapLayout 提前收行，下一句顺滑顶进锚点。
    /// </summary>
    private void UpdateBreathing(double position, double start, double end)
    {
        var duration = Math.Max(0.01, end - start);
        var elapsed = Math.Max(0, position - start);
        var exitStart = Math.Max(GapEntryScaleSeconds, duration - GapCollapseLeadSeconds - GapExitLeadSeconds);
        var motionEnd = Math.Min(duration, exitStart + GapExitLeadSeconds);

        // 三颗点平分 exitStart，最后一颗刚亮满立刻无缝接退场弹收。
        var segment = exitStart / _gapDots.Length;
        for (var i = 0; i < _gapDots.Length; i++)
        {
            var progress = segment <= 0 ? 1 : Math.Clamp((elapsed - i * segment) / segment, 0, 1);
            _gapDots[i].Opacity = BreathBase + (1 - BreathBase) * SmoothStep(progress);
        }

        double scale;
        double opacity;

        if (elapsed < exitStart)
        {
            var cycle = GapPulseSeconds * 2;
            var phase = (elapsed + GapPulseSeconds - (exitStart % cycle) + cycle) % cycle;
            var mix = (1 - Math.Cos(Math.PI * phase / GapPulseSeconds)) / 2;
            var breath = GapBreathMaxScale + (GapBreathMinScale - GapBreathMaxScale) * mix;
            scale = breath * EaseOutExpo(elapsed / GapEntryScaleSeconds);
            opacity = Math.Min(1.0, elapsed / GapEntryFadeSeconds);
        }
        else
        {
            var progress = Math.Clamp((elapsed - exitStart) / Math.Max(0.001, motionEnd - exitStart), 0, 1);
            if (progress <= GapExitPopProgress)
            {
                var ease = SmoothStep(progress / GapExitPopProgress);
                scale = GapBreathMinScale + (GapExitPopScale - GapBreathMinScale) * ease;
                opacity = 1.0;
            }
            else
            {
                var ease = SmoothStep((progress - GapExitPopProgress) / (1 - GapExitPopProgress));
                scale = GapExitPopScale * (1 - ease);
                opacity = 1 - ease;
            }
        }

        _dotsScale.ScaleX = _dotsScale.ScaleY = scale;
        _dots.Opacity = opacity;
    }

    private static double EaseOutExpo(double progress)
    {
        if (progress <= 0) return 0;
        if (progress >= 1) return 1;
        return 1 - Math.Pow(2, -10 * progress);
    }

    private static double SmoothStep(double progress)
    {
        var t = Math.Clamp(progress, 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>
    /// 统一算间奏区间：返回 true 表示正在显示点点；
    /// collapsing 为 true 表示进入下一句前最后 0.5s 的收行窗口，点点已退场、画面提前锁住下一句。
    /// </summary>
    private bool TryGetGapRange(LyricsPanelFrame frame, out double start, out double end, out bool collapsing)
    {
        start = 0;
        end = 0;
        collapsing = false;

        var lines = _document?.Lines;
        if (lines is null || lines.Count == 0) return false;

        if (frame.LineIndex < 0)
        {
            start = 0;
            end = lines[0].Start;
            if (end < GapSeconds || frame.Position < 0 || frame.Position >= end) return false;

            if (frame.Position >= end - GapCollapseLeadSeconds)
            {
                collapsing = true;
                return false;
            }

            return true;
        }

        if (frame.LineIndex + 1 >= lines.Count) return false;

        var current = lines[frame.LineIndex];
        var next = lines[frame.LineIndex + 1];

        // 没有可靠行尾时间就认不出间奏，宁可不出点也别乱闪。
        if (current.End <= current.Start) return false;

        start = current.End;
        end = next.Start;
        if (end - start < GapSeconds || frame.Position < start || frame.Position >= end) return false;

        if (frame.Position >= end - GapCollapseLeadSeconds)
        {
            collapsing = true;
            return false;
        }

        return true;
    }

    // —— 显隐 ——

    private void ShowPanel()
    {
        _shown = true;
        _viewport.IsHitTestVisible = !ClickThroughActive;

        BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        _toneWatcher.Refresh();
    }

    private void HidePanel()
    {
        if (!_shown) return;

        _shown = false;
        SetLockButtonVisible(false);
        _viewport.IsHitTestVisible = false;
        StopSweep();
        _dots.Visibility = Visibility.Collapsed;
        _dots.Opacity = 0;
        _dotsScale.ScaleX = _dotsScale.ScaleY = 1;
        _document = null;
        _activeIndex = -2;
        _activeRow = -2;
        _gap = false;
        _gapCollapsing = false;
        _scrollVelocity = 0;
        _lastSpringTick = 0;

        BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    // —— 落点记忆 ——

    /// <summary>有记忆用记忆，没有摆到工作区底部居中，往上留一点给任务栏。</summary>
    private void PlaceInitial()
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
        Top = area.Bottom - Height - 80;
        _placed = true;
    }

    private void Remember()
    {
        if (_closed || !_placed) return;

        UpdateButtonEdge();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(new PanelWindowMemory(Left, Top, Manual: true)));
        }
        catch (Exception)
        {
            // 位置记不住就记不住，下次回到默认落点，不值得弹错。
        }
    }

    private static PanelWindowMemory? ReadMemory()
    {
        try
        {
            if (!File.Exists(MemoryPath)) return null;
            return JsonSerializer.Deserialize<PanelWindowMemory>(File.ReadAllText(MemoryPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static MenuItem MenuItem(string header, Action click)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => click();
        return item;
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static BlurEffect CreateGlyphGlow()
    {
        var effect = new BlurEffect
        {
            Radius = 4.2,
            RenderingBias = RenderingBias.Quality
        };
        effect.Freeze();
        return effect;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 工具窗口 + 不激活：不占任务栏，点了也不会把主程序抢到前台。
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        SetWindowLong(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);

        // 穿透全权交给 PanelClickThrough：没歌整窗透掉，有歌且开启点击穿透时正文穿透、锁钮照常浮现可点。
        PanelClickThrough.Attach(this, HitTestLockButton, () => ClickThroughActive);
        _applyDesktopPin = PanelDesktopPin.Attach(this, () => _pinToDesktop);
    }

    private bool _pinToDesktop;
    private Action? _applyDesktopPin;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _toneWatcher.Dispose();
        StopSweep();
        Remember();
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    /// <summary>一行歌词：整行底字负责非当前时的样子，逐字层负责当前行的真实动画。</summary>
    private sealed class LineView(LyricLine source, Grid root, TextBlock baseText,
        ScaleTransform scale, BlurEffect blur, Canvas glyphLayer, List<GlyphView> glyphs)
    {
        public LyricLine Source { get; } = source;

        public Grid Root { get; } = root;

        /// <summary>量格和非当前行用的整行底字。</summary>
        public TextBlock Base { get; } = baseText;

        public ScaleTransform Scale { get; } = scale;

        public BlurEffect Blur { get; } = blur;

        public Canvas GlyphLayer { get; } = glyphLayer;

        public List<GlyphView> Glyphs { get; } = glyphs;

        public bool GlyphsBuilt { get; set; }

        /// <summary>整行文字只在第一次靠近可视区时填，切源时不会一次排四十几行。</summary>
        public bool TextReady { get; set; }
    }

    /// <summary>一个逐字块：自己的位移、缩放、擦亮渐变和光晕。</summary>
    private sealed class GlyphView(
        string text,
        double start,
        double end,
        bool latin,
        double width,
        Grid root,
        TextBlock baseText,
        TextBlock glow,
        TextBlock sung,
        LinearGradientBrush brush,
        GradientStop head,
        GradientStop edge,
        GradientStop tail,
        TranslateTransform move,
        ScaleTransform scale)
    {
        public string Text { get; } = text;

        public double Start { get; } = start;

        public double End { get; } = end;

        public bool Latin { get; } = latin;

        public double Width { get; } = width;

        public Grid Root { get; } = root;

        public TextBlock Base { get; } = baseText;

        public TextBlock Glow { get; } = glow;

        public TextBlock Sung { get; } = sung;

        public LinearGradientBrush Brush { get; } = brush;

        public GradientStop Head { get; } = head;

        public GradientStop Edge { get; } = edge;

        public GradientStop Tail { get; } = tail;

        public TranslateTransform Move { get; } = move;

        public ScaleTransform Scale { get; } = scale;

        public Color PrimaryColor { get; private set; } = edge.Color;

        public void SetTone(Color baseColor, Color primaryColor)
        {
            PrimaryColor = primaryColor;
            Base.Foreground = Frozen(new SolidColorBrush(baseColor));
            Glow.Foreground = Frozen(new SolidColorBrush(primaryColor));
            Head.Color = primaryColor;
            Edge.Color = primaryColor;
            // 已经唱完的字把尾巴一并换色，避免反色切换后半截残着旧颜色。
            if (Tail.Offset >= 0.999 && Tail.Color.A > 0)
                Tail.Color = primaryColor;
        }
    }
}
