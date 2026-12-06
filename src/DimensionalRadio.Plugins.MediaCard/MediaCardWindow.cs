using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.Plugins;
using DimensionalRadio.Plugins.Shared;
using Path = System.Windows.Shapes.Path;

namespace DimensionalRadio.Plugins.MediaCard;

internal sealed record MediaCardConfig(
    string Theme,
    bool CoverBackdrop,
    bool AccentFromCover,
    bool AutoInverse,
    bool WavyProgress,
    string SpectrumMode,
    SpectrumStyle SpectrumStyle,
    int SpectrumBands,
    int SpectrumSensitivity,
    bool ShowRomanization,
    bool ShowTranslation,
    bool ClickThrough,
    bool PinToDesktop,
    bool Topmost,
    bool Locked);

internal sealed record CardWindowMemory(double Left, double Top, bool Manual);

/// <summary>
/// 桌面迷你媒体卡片窗口：一块版面承担「静息展示」和「悬停播控」两种身份。
/// 数据直接吃宿主的 60fps 歌词帧和播放快照，不另开音频或系统采集。
/// </summary>
internal sealed class MediaCardWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;
    private const int WsExTransparent = 0x00000020;

    private const double CardWindowWidth = 436;
    private const double CardWindowHeight = 144;
    private const double CoverSize = 96;
    private const double IdleLingerMs = 800;
    private const double MetaScrollSpeed = 32;
    private const double MetaLoopPause = 1.5;

    private const double WaveHeight = 16;
    private const int WavePointCount = 120;
    private const double WaveLength = 26;
    private const double WaveCyclesPerSecond = 0.45;
    private const double WaveHeadTaper = 10;

    private const int MaximumSpectrumBands = 32;
    private const int MaximumVisualBands = MaximumSpectrumBands * 2;
    private const double MiniSpectrumHeight = 20;
    private const double MiniSpectrumMaxWidth = 68;
    private const double ImmersiveHeight = 24;
    private const double ImmersiveIdleOpacity = 0.56;

    private static readonly string[] ThemeCycle = ["跟随程序主题", "深色", "浅色", "透明", "封面取色"];
    private static readonly FontFamily CardFont = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
    private static readonly FontFamily IconFont = new("Segoe MDL2 Assets");

    private static readonly string MemoryPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "media-card-window.json");

    // 动态调色板：深色 / 浅色 / 透明反色（加重） / 封面取色
    private static readonly Color DarkAccent = Color.FromRgb(0x37, 0x8A, 0xDD);
    private static readonly Color LightAccent = Color.FromRgb(0x1F, 0x6F, 0xB2);

    private readonly IPluginContext _context;
    private readonly Action<string, string> _writeSetting;
    private readonly AdaptiveToneWatcher _toneWatcher;
    private readonly DispatcherTimer _idleTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(IdleLingerMs) };
    private readonly DispatcherTimer _fallbackTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };

    // 视觉骨架
    private readonly Border _card = new();
    private readonly Grid _cardContent = new();
    private readonly Border _backdropLayer = new();
    private readonly Image _backdropImage = new();
    private readonly Border _backdropScrim = new();

    private readonly Border _artFrame = new();
    private readonly Image _artImage = new();
    private readonly TextBlock _artPlaceholder = new();
    private readonly ScaleTransform _artScale = new(1, 1);

    private readonly ScrollViewer _metaViewport = MakeViewport();
    private readonly TextBlock _metaText = new();
    private readonly Border _metaGap = new() { Width = 48, Visibility = Visibility.Collapsed };
    private readonly TextBlock _metaRepeat = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _timeText = new();

    private readonly ScrollViewer _lyricViewport = MakeViewport();
    private readonly TextBlock _lyricBase = new();
    private readonly TextBlock _lyricHighlight = new();
    private readonly LinearGradientBrush _highlightMask = new() { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
    private readonly GradientStop _maskOn = new(Colors.White, 0);
    private readonly GradientStop _maskOff = new(Colors.Transparent, 0);

    private readonly Grid _idleBottomRow = new();
    private readonly StackPanel _secondaryLines = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer _romanViewport = MakeViewport();
    private readonly TextBlock _romanText = new();
    private readonly ScrollViewer _transViewport = MakeViewport();
    private readonly TextBlock _transText = new();

    private readonly Viewbox _miniSpectrumHost = new()
    {
        MaxWidth = MiniSpectrumMaxWidth,
        Height = MiniSpectrumHeight,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Bottom,
        HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(10, 0, 0, 2),
        IsHitTestVisible = false
    };
    private readonly Canvas _miniSpectrumCanvas = new();

    private readonly Canvas _immersiveCanvas = new()
    {
        Height = ImmersiveHeight,
        Margin = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Bottom,
        ClipToBounds = true,
        IsHitTestVisible = false,
        Opacity = 0,
        Visibility = Visibility.Collapsed
    };
    private SpectrumVisualSet? _spectrumVisual;
    private readonly SpectrumBandFollower[] _spectrumFollowers = new SpectrumBandFollower[MaximumVisualBands];
    private readonly float[] _spectrumRaw = new float[MaximumSpectrumBands];
    private readonly float[] _spectrumTarget = new float[MaximumVisualBands];
    private readonly float[] _spectrumFrame = new float[MaximumVisualBands];
    private double _immersiveLayoutWidth;
    private Brush _spectrumBrush = Frozen(new SolidColorBrush(DarkAccent));

    private readonly StackPanel _controlsPanel = new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
        Opacity = 0,
        IsHitTestVisible = false
    };
    private readonly Path _pauseIcon = new();
    private readonly Path _playIcon = new() { Visibility = Visibility.Collapsed };
    private readonly RotateTransform _pinRotation = new(0);
    private readonly List<Border> _buttonChromes = [];
    private readonly List<Shape> _primaryIcons = [];
    private readonly List<TextBlock> _chipIcons = [];
    private readonly Border _controlsDivider = new();

    // 底部进度条（静息细条贴底 + 悬停可拖动波浪/直线）
    private readonly Grid _progressHost = new() { Height = 18, Background = Brushes.Transparent, Cursor = Cursors.Hand };
    private readonly Grid _idleProgress = new() { VerticalAlignment = VerticalAlignment.Bottom, Height = 3, IsHitTestVisible = false };
    private readonly Border _idleTrack = new() { Height = 2.5, CornerRadius = new CornerRadius(1.25) };
    private readonly Border _idleFill = new() { Height = 2.5, CornerRadius = new CornerRadius(1.25), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };

    private readonly Grid _litProgress = new() { Opacity = 0, VerticalAlignment = VerticalAlignment.Center, Height = WaveHeight };
    private readonly Border _litTrack = new() { Height = 3, CornerRadius = new CornerRadius(1.5), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _litStraightFill = new() { Height = 3, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Width = 0 };
    private readonly Canvas _waveCanvas = new() { Height = WaveHeight, ClipToBounds = true, IsHitTestVisible = false };
    private readonly Polyline _waveLine = new() { StrokeThickness = 2.4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly PointCollection _wavePoints = new(WavePointCount);
    private readonly Ellipse _seekThumb = new() { Width = 9, Height = 9, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly TranslateTransform _thumbMove = new();

    // 运行状态
    private MediaCardConfig _config = new("深色", true, true, true, true, "右下角迷你", SpectrumStyle.Bars, 16, 100, true, true, false, false, true, false);
    private CardPalette _palette = CardPalette.Dark(DarkAccent);
    private bool _usesLightText = true;
    private bool _isLit;
    private bool _draggingSeek;
    private double _dragFraction;
    private bool _closed;
    private bool _placed;

    private byte[]? _lastCoverBytes;
    private Color? _coverAccent;
    private Color? _coverBase;
    private string _trackTitle = string.Empty;
    private string _trackArtist = string.Empty;
    private double _duration;
    private double _position;
    private bool _playing;

    private LyricDocument? _document;
    private int _lineIndex = -2;
    private string _displayedLyric = string.Empty;
    private double _lyricProgress;
    private bool _metaScrollable;
    private double _metaCycleWidth;
    private double _metaOffset;
    private double _metaPauseRemaining;

    private double _wavePhase;
    private double _waveAmplitude;
    private long _lastFrameTick;

    public MediaCardWindow(IPluginContext context, Func<string, string> readSetting, Action<string, string> writeSetting)
    {
        _context = context;
        _writeSetting = writeSetting;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = readSetting("topmost") is not ("0" or "false" or "False");
        Width = CardWindowWidth;
        Height = CardWindowHeight;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        FontFamily = CardFont;

        BuildVisualTree();

        _toneWatcher = new AdaptiveToneWatcher(this, () => IsVisible && _config.Theme == "透明" && _config.AutoInverse,
            ToneRegions, ApplyTransparentTone);

        _idleTimer.Tick += (_, _) =>
        {
            _idleTimer.Stop();
            if (!_card.IsMouseOver && !_draggingSeek) SetLit(false);
        };

        // 没加载歌词面板帧驱动时（极少数边界），兜底半秒同步一次播放快照。
        _fallbackTimer.Tick += (_, _) => SyncPlayback();
        _fallbackTimer.Start();

        PlaceInitial();
        SyncPlayback();
    }

    // —— IManagedPanelWindow ——
    public bool Locked => _config.Locked;
    public PanelBounds Bounds => new(Left, Top, Width, Height);
    public void SetLocked(bool locked) => _writeSetting("locked", locked ? "true" : "false");

    // —— 外部配置与帧入口 ——

    public void ApplyConfig(MediaCardConfig config)
    {
        if (_closed) return;

        var themeChanged = _config.Theme != config.Theme ||
                           _config.CoverBackdrop != config.CoverBackdrop ||
                           _config.AccentFromCover != config.AccentFromCover ||
                           _config.AutoInverse != config.AutoInverse ||
                           _config.ClickThrough != config.ClickThrough ||
                           _config.Locked != config.Locked;

        var spectrumChanged = _spectrumVisual is null ||
                              _config.SpectrumMode != config.SpectrumMode ||
                              _config.SpectrumStyle != config.SpectrumStyle ||
                              _config.SpectrumBands != config.SpectrumBands ||
                              _config.SpectrumSensitivity != config.SpectrumSensitivity;

        _config = config;

        var effectiveTopmost = !config.PinToDesktop && config.Topmost;
        if (Topmost != effectiveTopmost) Topmost = effectiveTopmost;
        _applyDesktopPin?.Invoke();
        AnimatePinIcon(effectiveTopmost);

        SetClickThrough(config.Theme == "透明" && config.ClickThrough && config.Locked);

        var watchTone = config.Theme == "透明" && config.AutoInverse;
        _toneWatcher.SetEnabled(watchTone);
        if (!watchTone) _usesLightText = config.Theme != "浅色";

        _waveCanvas.Visibility = config.WavyProgress ? Visibility.Visible : Visibility.Collapsed;
        _litStraightFill.Visibility = config.WavyProgress ? Visibility.Collapsed : Visibility.Visible;

        var isMini = config.SpectrumMode == "右下角迷你";
        var isImmersive = config.SpectrumMode == "底边沉浸式";
        _miniSpectrumHost.Visibility = isMini ? Visibility.Visible : Visibility.Collapsed;
        _immersiveCanvas.Visibility = isImmersive ? Visibility.Visible : Visibility.Collapsed;

        if (themeChanged) ApplyTheme();
        if (spectrumChanged) RebuildCardSpectrum();

        if (isImmersive)
        {
            _immersiveCanvas.BeginAnimation(OpacityProperty, null);
            _immersiveCanvas.Opacity = _isLit ? 0 : ImmersiveIdleOpacity;
        }
        UpdateSecondaryVisibility();
    }

    public void SyncPlayback()
    {
        if (_closed) return;

        var playback = _context.GetPlayback();
        if (playback is null || !playback.HasSession)
        {
            _playing = false;
            _duration = 0;
            _position = 0;
            UpdateTrackMeta("次元电台", "等待播放");
            UpdateTimeText();
            UpdatePlayPauseIcon();
            return;
        }

        _playing = playback.IsPlaying;
        _duration = playback.DurationSeconds;
        if (!_draggingSeek) _position = playback.PositionSeconds;

        UpdateTrackMeta(playback.Title, playback.Artist);
        UpdateCover(_context.GetCoverImage());
        UpdateTimeText();
        UpdatePlayPauseIcon();
    }

    /// <summary>宿主 60fps 推送歌词帧，顺带驱动跑马灯、逐字擦亮与波浪进度条。</summary>
    public void Render(LyricsPanelFrame frame)
    {
        if (_closed) return;

        var now = Stopwatch.GetTimestamp();
        var dt = _lastFrameTick == 0 ? 1.0 / 60.0 : (now - _lastFrameTick) / (double)Stopwatch.Frequency;
        _lastFrameTick = now;
        dt = Math.Clamp(dt, 0.001, 0.05);

        // 同步播放状态与时间轴
        var playback = _context.GetPlayback();
        if (playback is { HasSession: true })
        {
            _playing = frame.Playing;
            _duration = playback.DurationSeconds;
            if (!_draggingSeek) _position = frame.Position;
            UpdateTrackMeta(playback.Title, playback.Artist);
            UpdateCover(_context.GetCoverImage());
        }
        else
        {
            _playing = false;
            _duration = 0;
            _position = 0;
            UpdateTrackMeta("次元电台", "等待播放");
        }

        UpdatePlayPauseIcon();
        UpdateTimeText();
        UpdateLyrics(frame);
        StepMarquee(dt);
        StepProgress(dt);
        StepMiniSpectrum(dt);
    }

    // —— 视觉树搭建 ——

    private void BuildVisualTree()
    {
        _highlightMask.GradientStops.Add(new GradientStop(Colors.White, 0));
        _highlightMask.GradientStops.Add(_maskOn);
        _highlightMask.GradientStops.Add(_maskOff);
        _highlightMask.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        SetScan(0);

        for (var i = 0; i < WavePointCount; i++)
            _wavePoints.Add(new Point(0, WaveHeight / 2));
        _waveLine.Points = _wavePoints;

        // 模糊封面底图
        _backdropImage.Stretch = Stretch.UniformToFill;
        _backdropImage.Effect = new BlurEffect { Radius = 32, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
        _backdropScrim.Background = Frozen(new SolidColorBrush(Color.FromArgb(0xB3, 0x00, 0x00, 0x00)));

        var backdropGrid = new Grid();
        backdropGrid.Children.Add(_backdropImage);
        backdropGrid.Children.Add(_backdropScrim);
        _backdropLayer.CornerRadius = new CornerRadius(15);
        _backdropLayer.ClipToBounds = true;
        _backdropLayer.Opacity = 0;
        _backdropLayer.IsHitTestVisible = false;
        _backdropLayer.Child = backdropGrid;

        // 封面框
        _artImage.Stretch = Stretch.UniformToFill;
        _artPlaceholder.FontFamily = IconFont;
        _artPlaceholder.Text = "\uE8D6";
        _artPlaceholder.FontSize = 28;
        _artPlaceholder.HorizontalAlignment = HorizontalAlignment.Center;
        _artPlaceholder.VerticalAlignment = VerticalAlignment.Center;
        _artPlaceholder.Opacity = 0.5;

        var artInner = new Grid();
        artInner.Children.Add(_artPlaceholder);
        artInner.Children.Add(_artImage);

        _artFrame.Width = CoverSize;
        _artFrame.Height = CoverSize;
        _artFrame.CornerRadius = new CornerRadius(9);
        _artFrame.ClipToBounds = true;
        _artFrame.RenderTransformOrigin = new Point(0.5, 0.5);
        _artFrame.RenderTransform = _artScale;
        _artFrame.Child = artInner;
        _artFrame.Clip = new RectangleGeometry(new Rect(0, 0, CoverSize, CoverSize), 9, 9);

        // 第一行：曲目跑马灯 + 右侧时间锚点
        _metaText.FontSize = 12;
        _metaRepeat.FontSize = 12;
        var metaStack = new StackPanel { Orientation = Orientation.Horizontal };
        metaStack.Children.Add(_metaText);
        metaStack.Children.Add(_metaGap);
        metaStack.Children.Add(_metaRepeat);
        _metaViewport.Content = metaStack;

        _timeText.FontSize = 11;
        _timeText.VerticalAlignment = VerticalAlignment.Center;
        _timeText.Margin = new Thickness(8, 0, 0, 0);
        _timeText.IsHitTestVisible = false;

        var topRow = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_metaViewport, 0);
        Grid.SetColumn(_timeText, 1);
        topRow.Children.Add(_metaViewport);
        topRow.Children.Add(_timeText);

        // 第二行：逐字擦亮主歌词
        _lyricBase.FontSize = 17;
        _lyricBase.FontWeight = FontWeights.SemiBold;
        _lyricHighlight.FontSize = 17;
        _lyricHighlight.FontWeight = FontWeights.SemiBold;
        _lyricHighlight.OpacityMask = _highlightMask;

        var lyricGrid = new Grid();
        lyricGrid.Children.Add(_lyricBase);
        lyricGrid.Children.Add(_lyricHighlight);
        _lyricViewport.Margin = new Thickness(0, 0, 0, 6);
        _lyricViewport.Content = lyricGrid;

        // 第三行：静息副行 vs 悬停播控按钮
        _romanText.FontSize = 11;
        _romanText.LineHeight = 13;
        _romanText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _romanViewport.Content = _romanText;
        _romanViewport.Visibility = Visibility.Collapsed;

        _transText.FontSize = 11;
        _transText.LineHeight = 13;
        _transText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _transViewport.Content = _transText;
        _transViewport.Visibility = Visibility.Collapsed;

        _secondaryLines.Children.Add(_romanViewport);
        _secondaryLines.Children.Add(_transViewport);

        _miniSpectrumHost.Child = _miniSpectrumCanvas;

        _idleBottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _idleBottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_secondaryLines, 0);
        Grid.SetColumn(_miniSpectrumHost, 1);
        _idleBottomRow.Children.Add(_secondaryLines);
        _idleBottomRow.Children.Add(_miniSpectrumHost);

        BuildControlsPanel();

        var bottomTextSlot = new Grid { Height = 30 };
        bottomTextSlot.Children.Add(_idleBottomRow);
        bottomTextSlot.Children.Add(_controlsPanel);

        var textColumn = new StackPanel
        {
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        textColumn.Children.Add(topRow);
        textColumn.Children.Add(_lyricViewport);
        textColumn.Children.Add(bottomTextSlot);

        // 底部进度条
        _idleProgress.Children.Add(_idleTrack);
        _idleProgress.Children.Add(_idleFill);

        _waveCanvas.Children.Add(_waveLine);
        _seekThumb.RenderTransform = _thumbMove;
        _litProgress.Children.Add(_litTrack);
        _litProgress.Children.Add(_litStraightFill);
        _litProgress.Children.Add(_waveCanvas);
        _litProgress.Children.Add(_seekThumb);

        _progressHost.Children.Add(_idleProgress);
        _progressHost.Children.Add(_litProgress);
        _progressHost.MouseLeftButtonDown += Progress_OnMouseDown;
        _progressHost.MouseMove += Progress_OnMouseMove;
        _progressHost.MouseLeftButtonUp += Progress_OnMouseUp;

        // 主网格
        var layout = new Grid { Margin = new Thickness(14, 12, 14, 0) };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CoverSize) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CoverSize) });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });

        Grid.SetRow(_artFrame, 0);
        Grid.SetColumn(_artFrame, 0);
        Grid.SetRow(textColumn, 0);
        Grid.SetColumn(textColumn, 1);
        Grid.SetRow(_progressHost, 1);
        Grid.SetColumn(_progressHost, 0);
        Grid.SetColumnSpan(_progressHost, 2);
        _progressHost.Margin = new Thickness(0, 4, 0, 4);

        layout.Children.Add(_artFrame);
        layout.Children.Add(textColumn);
        layout.Children.Add(_progressHost);

        // 底边沉浸式频谱：放在进度条正上方并与进度条等宽对齐，不遮挡封面、文字或进度条。
        var immersiveMask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 1),
            EndPoint = new Point(0, 0)
        };
        immersiveMask.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0));
        immersiveMask.GradientStops.Add(new GradientStop(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF), 0.55));
        immersiveMask.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1));
        immersiveMask.Freeze();
        _immersiveCanvas.OpacityMask = immersiveMask;

        _cardContent.Children.Add(_backdropLayer);
        _cardContent.Children.Add(_immersiveCanvas);
        _cardContent.Children.Add(layout);
        _cardContent.SizeChanged += (_, _) =>
        {
            if (_cardContent.ActualWidth > 0 && _cardContent.ActualHeight > 0)
                _cardContent.Clip = new RectangleGeometry(new Rect(0, 0, _cardContent.ActualWidth, _cardContent.ActualHeight), 15, 15);
            if (_config.SpectrumMode == "底边沉浸式" && Math.Abs(_cardContent.ActualWidth - _immersiveLayoutWidth) > 0.5)
                RebuildCardSpectrum();
            UpdateMetaScrollState();
        };

        _card.Margin = new Thickness(6);
        _card.CornerRadius = new CornerRadius(16);
        _card.BorderThickness = new Thickness(1);
        _card.Child = _cardContent;

        _card.MouseEnter += (_, _) =>
        {
            _idleTimer.Stop();
            SetLit(true);
        };
        _card.MouseLeave += (_, _) =>
        {
            if (_draggingSeek) return;
            _idleTimer.Stop();
            _idleTimer.Start();
        };
        _card.MouseLeftButtonDown += Card_OnMouseLeftButtonDown;
        _card.MouseRightButtonUp += Card_OnMouseRightButtonUp;

        Content = _card;
    }

    private void BuildControlsPanel()
    {
        // 上一首
        var prevCanvas = new Canvas { Width = 9, Height = 11 };
        var prevBar = new Rectangle { Width = 1.5, Height = 9 };
        Canvas.SetLeft(prevBar, 0);
        Canvas.SetTop(prevBar, 1);
        var prevTri = new Path { Data = Geometry.Parse("M8,1 L2,5.5 L8,10 Z") };
        prevCanvas.Children.Add(prevBar);
        prevCanvas.Children.Add(prevTri);
        _primaryIcons.Add(prevBar);
        _primaryIcons.Add(prevTri);
        _controlsPanel.Children.Add(MakeKeyButton(prevCanvas, "上一首", () => _context.SendMediaCommand(MediaCommand.Previous)));

        // 播放/暂停
        _pauseIcon.Data = Geometry.Parse("M0.5,1 L3,1 L3,10 L0.5,10 Z M5.5,1 L8,1 L8,10 L5.5,10 Z");
        _playIcon.Data = Geometry.Parse("M1,0.5 L8.5,5.5 L1,10.5 Z");
        var playGrid = new Grid { Width = 9, Height = 11 };
        playGrid.Children.Add(_pauseIcon);
        playGrid.Children.Add(_playIcon);
        var playBtn = MakeKeyButton(playGrid, "播放/暂停", () => _context.SendMediaCommand(MediaCommand.PlayPause));
        playBtn.Margin = new Thickness(6, 0, 0, 0);
        _controlsPanel.Children.Add(playBtn);

        // 下一首
        var nextCanvas = new Canvas { Width = 9, Height = 11 };
        var nextTri = new Path { Data = Geometry.Parse("M1,1 L7,5.5 L1,10 Z") };
        var nextBar = new Rectangle { Width = 1.5, Height = 9 };
        Canvas.SetLeft(nextBar, 7.5);
        Canvas.SetTop(nextBar, 1);
        nextCanvas.Children.Add(nextTri);
        nextCanvas.Children.Add(nextBar);
        _primaryIcons.Add(nextTri);
        _primaryIcons.Add(nextBar);
        var nextBtn = MakeKeyButton(nextCanvas, "下一首", () => _context.SendMediaCommand(MediaCommand.Next));
        nextBtn.Margin = new Thickness(6, 0, 0, 0);
        _controlsPanel.Children.Add(nextBtn);

        // 分隔线
        _controlsDivider.Width = 1;
        _controlsDivider.Height = 16;
        _controlsDivider.Margin = new Thickness(8, 0, 8, 0);
        _controlsPanel.Children.Add(_controlsDivider);

        // 置顶
        var pinGlyph = MakeGlyph("\uE718");
        pinGlyph.RenderTransformOrigin = new Point(0.5, 0.5);
        pinGlyph.RenderTransform = _pinRotation;
        _chipIcons.Add(pinGlyph);
        _controlsPanel.Children.Add(MakeKeyButton(pinGlyph, "切换置顶", () =>
        {
            if (_config.PinToDesktop)
            {
                _writeSetting("pinToDesktop", "false");
                _writeSetting("topmost", "true");
            }
            else
            {
                _writeSetting("topmost", _config.Topmost ? "false" : "true");
            }
        }));

        // 切配色
        var themeGlyph = MakeGlyph("\uE790");
        _chipIcons.Add(themeGlyph);
        var themeBtn = MakeKeyButton(themeGlyph, "切换配色", CycleTheme);
        themeBtn.Margin = new Thickness(6, 0, 0, 0);
        _controlsPanel.Children.Add(themeBtn);

        // 关闭
        var closeGlyph = MakeGlyph("\uE8BB");
        _chipIcons.Add(closeGlyph);
        var closeBtn = MakeKeyButton(closeGlyph, "关闭", () => _writeSetting("enabled", "false"));
        closeBtn.Margin = new Thickness(6, 0, 0, 0);
        _controlsPanel.Children.Add(closeBtn);
    }

    private Border MakeKeyButton(UIElement content, string tooltip, Action onClick)
    {
        var border = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = new Grid { Children = { content }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };

        border.MouseEnter += (_, _) => border.Background = Paint(_palette.ChromeHover);
        border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        border.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            border.Background = Paint(_palette.ChromePressed);
        };
        border.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            border.Background = border.IsMouseOver ? Paint(_palette.ChromeHover) : Brushes.Transparent;
            onClick();
        };

        _buttonChromes.Add(border);
        return border;
    }

    private static TextBlock MakeGlyph(string glyph) => new()
    {
        FontFamily = IconFont,
        Text = glyph,
        FontSize = 12,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static ScrollViewer MakeViewport() => new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        CanContentScroll = false,
        Focusable = false,
        IsHitTestVisible = false
    };

    // —— 双态切换（静息 <-> 点亮） ——

    private void SetLit(bool lit)
    {
        if (_isLit == lit) return;
        _isLit = lit;

        var duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        AnimateOpacity(_idleBottomRow, lit ? 0 : 1, duration, ease);
        AnimateOpacity(_controlsPanel, lit ? 1 : 0, duration, ease);
        _controlsPanel.IsHitTestVisible = lit;

        if (_config.SpectrumMode == "底边沉浸式")
            AnimateOpacity(_immersiveCanvas, lit ? 0 : ImmersiveIdleOpacity, duration, ease);

        AnimateOpacity(_idleProgress, lit ? 0 : 1, duration, ease);
        AnimateOpacity(_litProgress, lit ? 1 : 0, duration, ease);

        var scale = lit ? 0.92 : 1.0;
        _artScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
        _artScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
    }

    private static void AnimateOpacity(UIElement element, double target, TimeSpan duration, IEasingFunction ease) =>
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(target, duration) { EasingFunction = ease });

    private void AnimatePinIcon(bool topmost)
    {
        var target = topmost ? 0.0 : 45.0;
        _pinRotation.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    // —— 歌词、跑马灯与波浪进度条 ——

    private void UpdateTrackMeta(string title, string artist)
    {
        if (_trackTitle == title && _trackArtist == artist) return;

        _trackTitle = title;
        _trackArtist = artist;

        var combined = string.IsNullOrWhiteSpace(artist) ? title : $"{title} · {artist}";
        _metaText.Text = combined;
        _metaRepeat.Text = combined;
        UpdateMetaScrollState();
    }

    private void UpdateMetaScrollState()
    {
        _metaText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var textWidth = _metaText.DesiredSize.Width;
        var viewWidth = _metaViewport.ActualWidth;

        _metaScrollable = viewWidth > 10 && textWidth > viewWidth + 1;
        _metaGap.Visibility = _metaScrollable ? Visibility.Visible : Visibility.Collapsed;
        _metaRepeat.Visibility = _metaScrollable ? Visibility.Visible : Visibility.Collapsed;
        _metaCycleWidth = textWidth + _metaGap.Width;
        _metaOffset = 0;
        _metaPauseRemaining = MetaLoopPause;
        _metaViewport.ScrollToHorizontalOffset(0);
    }

    private void StepMarquee(double dt)
    {
        if (!_metaScrollable || _metaCycleWidth <= 0) return;

        if (_metaPauseRemaining > 0)
        {
            _metaPauseRemaining -= dt;
            return;
        }

        _metaOffset += MetaScrollSpeed * dt;
        if (_metaOffset >= _metaCycleWidth)
        {
            _metaOffset = 0;
            _metaPauseRemaining = MetaLoopPause;
        }

        _metaViewport.ScrollToHorizontalOffset(_metaOffset);
    }

    private void UpdateLyrics(LyricsPanelFrame frame)
    {
        if (!frame.HasTrack || frame.Document is null || frame.Document.Lines.Count == 0 || frame.LineIndex < 0)
        {
            var fallback = string.IsNullOrWhiteSpace(_trackTitle) ? "暂无歌词" : _trackTitle;
            if (_displayedLyric != fallback)
            {
                _displayedLyric = fallback;
                _lyricBase.Text = fallback;
                _lyricHighlight.Text = fallback;
                _romanText.Text = string.Empty;
                _transText.Text = string.Empty;
                UpdateSecondaryVisibility();
                _lyricViewport.ScrollToHorizontalOffset(0);
            }

            SetScan(1);
            return;
        }

        var line = frame.Document.Lines[frame.LineIndex];
        var changed = !ReferenceEquals(frame.Document, _document) || _lineIndex != frame.LineIndex;
        if (changed)
        {
            _document = frame.Document;
            _lineIndex = frame.LineIndex;
            _displayedLyric = line.Text;
            _lyricBase.Text = line.Text;
            _lyricHighlight.Text = line.Text;
            _romanText.Text = line.Romanization ?? string.Empty;
            _transText.Text = line.Translation ?? string.Empty;
            UpdateSecondaryVisibility();
        }

        _lyricProgress = ComputeLineProgress(line, frame.Position);
        // 只有真实逐字歌词才做扫描高亮；纯逐行歌词直接整行点亮，不假装匀速扫字。
        SetScan(line.Words.Count > 0 ? _lyricProgress : 1);

        // 超宽歌词与副行按当前进度平滑平移，不截断尾巴。
        ScrollHorizontally(_lyricViewport, _lyricBase, _lyricProgress);
        if (_romanViewport.Visibility == Visibility.Visible) ScrollHorizontally(_romanViewport, _romanText, _lyricProgress);
        if (_transViewport.Visibility == Visibility.Visible) ScrollHorizontally(_transViewport, _transText, _lyricProgress);
    }

    private static double ComputeLineProgress(LyricLine line, double position)
    {
        if (line.Words.Count > 0 && line.Text.Length > 0)
        {
            var totalChars = Math.Max(1, line.Text.Length);
            var passed = 0.0;

            foreach (var word in line.Words)
            {
                if (position >= word.End)
                {
                    passed += word.Text.Length;
                    continue;
                }

                if (position > word.Start)
                {
                    var frac = (position - word.Start) / Math.Max(0.001, word.End - word.Start);
                    passed += word.Text.Length * Math.Clamp(frac, 0, 1);
                }

                break;
            }

            return Math.Clamp(passed / totalChars, 0, 1);
        }

        var duration = line.End - line.Start;
        if (duration <= 0.05) return 1;
        return Math.Clamp((position - line.Start) / duration, 0, 1);
    }

    private static void ScrollHorizontally(ScrollViewer viewport, TextBlock text, double progress)
    {
        var maxScroll = text.ActualWidth - viewport.ActualWidth;
        if (maxScroll <= 1)
        {
            if (viewport.HorizontalOffset > 0) viewport.ScrollToHorizontalOffset(0);
            return;
        }

        // 前 15% 留在句首，中间 70% 平滑滚到句尾，后 15% 停在句尾，阅读最舒服。
        var normalized = Math.Clamp((progress - 0.15) / 0.70, 0, 1);
        viewport.ScrollToHorizontalOffset(maxScroll * normalized);
    }

    private void SetScan(double progress)
    {
        var p = Math.Clamp(progress, 0, 1);
        const double feather = 0.04;
        _maskOn.Offset = Math.Max(0, p - feather);
        _maskOff.Offset = p >= 0.999 ? 1.0 : Math.Min(1, p + feather * 0.5);
        _maskOff.Color = p >= 0.999 ? Colors.White : Colors.Transparent;
    }

    private void UpdateSecondaryVisibility()
    {
        _romanViewport.Visibility = _config.ShowRomanization && !string.IsNullOrWhiteSpace(_romanText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _transViewport.Visibility = _config.ShowTranslation && !string.IsNullOrWhiteSpace(_transText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void StepProgress(double dt)
    {
        var width = _progressHost.ActualWidth;
        if (width <= 1) return;

        var fraction = _draggingSeek
            ? _dragFraction
            : _duration > 0 ? Math.Clamp(_position / _duration, 0, 1) : 0;

        var playedWidth = width * fraction;
        _idleFill.Width = playedWidth;
        _litStraightFill.Width = playedWidth;
        _thumbMove.X = Math.Clamp(playedWidth - _seekThumb.Width / 2, 0, Math.Max(0, width - _seekThumb.Width));

        if (!_config.WavyProgress || !_isLit) return;

        // 播放时轻柔波动，暂停时振幅平滑归零变直。
        var targetAmp = _playing ? 2.4 : 0.0;
        _waveAmplitude += (targetAmp - _waveAmplitude) * Math.Min(1, dt * 8);
        if (_playing) _wavePhase += 2 * Math.PI * WaveCyclesPerSecond * dt;

        var midY = WaveHeight / 2;
        if (playedWidth < 1)
        {
            _waveLine.Visibility = Visibility.Collapsed;
            return;
        }

        _waveLine.Visibility = Visibility.Visible;
        for (var i = 0; i < WavePointCount; i++)
        {
            var ratio = i / (double)(WavePointCount - 1);
            var x = ratio * playedWidth;
            var headFade = Math.Clamp((playedWidth - x) / WaveHeadTaper, 0, 1);
            var tailFade = Math.Clamp(x / WaveHeadTaper, 0, 1);
            var y = midY + Math.Sin(x / WaveLength * 2 * Math.PI - _wavePhase) * _waveAmplitude * headFade * tailFade;
            _wavePoints[i] = new Point(x, y);
        }
    }

    private static SpectrumVisualTheme CardSpectrumTheme() => new(
        UseMasks: true,
        ShowPeakMarkers: false,
        BarBaseOpacity: 0.52,
        DotOpacity: 0.88,
        UnlitPixelOpacity: SpectrumGeometry.UnlitPixelOpacity);

    /// <summary>按当前模式、样式、柱数和灵敏度重建卡片频谱视觉树（与桌面频谱共用同一套 6 样式渲染器）。</summary>
    private void RebuildCardSpectrum()
    {
        _spectrumVisual?.Clear();
        _spectrumVisual = null;
        _miniSpectrumCanvas.Children.Clear();
        _immersiveCanvas.Children.Clear();

        if (_config.SpectrumMode == "关闭") return;

        var bands = Math.Clamp(_config.SpectrumBands, 12, MaximumSpectrumBands);
        if (_config.SpectrumMode == "底边沉浸式")
        {
            var width = _cardContent.ActualWidth > 10 ? _cardContent.ActualWidth : CardWindowWidth - 20;
            _immersiveLayoutWidth = width;
            var visualBands = bands * 2;
            _spectrumVisual = new SpectrumVisualSet(
                _immersiveCanvas, _config.SpectrumStyle, visualBands, ImmersiveHeight,
                _spectrumBrush, CardSpectrumTheme(), _config.SpectrumSensitivity,
                showPeakMarkers: false, spanWidthDip: width);
            _spectrumVisual.Clear();
            return;
        }

        _miniSpectrumCanvas.Width = SpectrumGeometry.CalculateContentWidthDip(bands);
        _miniSpectrumCanvas.Height = MiniSpectrumHeight;
        _spectrumVisual = new SpectrumVisualSet(
            _miniSpectrumCanvas, _config.SpectrumStyle, bands, MiniSpectrumHeight,
            _spectrumBrush, CardSpectrumTheme(), _config.SpectrumSensitivity,
            showPeakMarkers: false);
        _spectrumVisual.Clear();
    }

    /// <summary>静息态驱动卡片频谱（右下角迷你或底边沉浸式）：吃宿主共享 FFT，支持 6 种样式与自定义柱数/灵敏度。</summary>
    private void StepMiniSpectrum(double dt)
    {
        if (_isLit || _config.SpectrumMode == "关闭") return;
        if (_spectrumVisual is null) RebuildCardSpectrum();
        if (_spectrumVisual is null) return;

        var isImmersive = _config.SpectrumMode == "底边沉浸式";
        if (isImmersive && _cardContent.ActualWidth > 10 && Math.Abs(_cardContent.ActualWidth - _immersiveLayoutWidth) > 0.5)
        {
            RebuildCardSpectrum();
            if (_spectrumVisual is null) return;
        }

        var rawCount = Math.Clamp(_config.SpectrumBands, 12, MaximumSpectrumBands);
        var hasAudio = _playing && _context.ReadAudioSpectrum(_spectrumRaw.AsSpan(0, rawCount));
        if (!hasAudio) _spectrumRaw.AsSpan(0, rawCount).Clear();

        var count = isImmersive ? rawCount * 2 : rawCount;
        if (isImmersive)
        {
            for (var i = 0; i < rawCount; i++)
            {
                _spectrumTarget[i] = _spectrumRaw[i];
                _spectrumTarget[count - 1 - i] = _spectrumRaw[i];
            }
        }
        else
        {
            _spectrumRaw.AsSpan(0, rawCount).CopyTo(_spectrumTarget);
        }

        var elapsed = TimeSpan.FromSeconds(dt);
        for (var i = 0; i < count; i++)
        {
            _spectrumFollowers[i].Advance(_spectrumTarget[i], elapsed, SpectrumMotion.FastDuration);
            _spectrumFrame[i] = _spectrumFollowers[i].Level;
        }

        _spectrumVisual.ApplyLevels(_spectrumFrame.AsSpan(0, count), animate: false);
    }

    private void UpdateTimeText()
    {
        if (_duration <= 0)
        {
            _timeText.Text = string.Empty;
            return;
        }

        var current = _draggingSeek ? _dragFraction * _duration : _position;
        _timeText.Text = $"{FormatClock(current)} / {FormatClock(_duration)}";
    }

    private static string FormatClock(double seconds)
    {
        var clamped = Math.Max(0, (int)Math.Floor(seconds));
        return $"{clamped / 60:00}:{clamped % 60:00}";
    }

    private void UpdatePlayPauseIcon()
    {
        _pauseIcon.Visibility = _playing ? Visibility.Visible : Visibility.Collapsed;
        _playIcon.Visibility = _playing ? Visibility.Collapsed : Visibility.Visible;
    }

    // —— 进度条拖动 Seek ——

    private void Progress_OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isLit || _duration <= 0) return;

        e.Handled = true;
        _draggingSeek = true;
        _progressHost.CaptureMouse();
        _dragFraction = FractionAt(e.GetPosition(_progressHost).X);
        UpdateTimeText();
        StepProgress(0.016);
    }

    private void Progress_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingSeek) return;

        _dragFraction = FractionAt(e.GetPosition(_progressHost).X);
        UpdateTimeText();
        StepProgress(0.016);
    }

    private void Progress_OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingSeek) return;

        e.Handled = true;
        _draggingSeek = false;
        _progressHost.ReleaseMouseCapture();

        var targetSeconds = FractionAt(e.GetPosition(_progressHost).X) * _duration;
        _position = targetSeconds;
        _context.SendMediaCommand(MediaCommand.Seek, targetSeconds);

        if (!_card.IsMouseOver)
        {
            _idleTimer.Stop();
            _idleTimer.Start();
        }
    }

    private double FractionAt(double x) =>
        _progressHost.ActualWidth <= 1 ? 0 : Math.Clamp(x / _progressHost.ActualWidth, 0, 1);

    // —— 封面解码与提主色 ——

    private void UpdateCover(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _lastCoverBytes)) return;
        _lastCoverBytes = bytes;

        if (bytes is not { Length: > 0 })
        {
            _artImage.Source = null;
            _backdropImage.Source = null;
            _artPlaceholder.Visibility = Visibility.Visible;
            _coverAccent = null;
            _coverBase = null;
            ApplyTheme();
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            using var stream = new MemoryStream(bytes, writable: false);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.StreamSource = null;
            bmp.Freeze();

            _artImage.Source = bmp;
            _backdropImage.Source = bmp;
            _artPlaceholder.Visibility = Visibility.Collapsed;
            SyncCoverAccentFromHost();
            ApplyTheme();
        }
        catch
        {
            _artImage.Source = null;
            _backdropImage.Source = null;
            _artPlaceholder.Visibility = Visibility.Visible;
        }
    }

    /// <summary>直接从宿主契约读取统一的直方图封面强调色，与频谱等挂件保持 100% 一致。</summary>
    private void SyncCoverAccentFromHost()
    {
        var hex = _context.GetCoverAccent();
        if (string.IsNullOrWhiteSpace(hex))
        {
            _coverAccent = null;
            _coverBase = null;
            return;
        }

        try
        {
            var accent = (Color)ColorConverter.ConvertFromString(hex);
            _coverAccent = accent;
            // 「封面取色」模式的深色底板从统一强调色压暗派生，保证色相协调。
            _coverBase = Color.FromArgb(
                0xEB,
                (byte)Math.Clamp(accent.R * 0.24, 16, 68),
                (byte)Math.Clamp(accent.G * 0.24, 16, 68),
                (byte)Math.Clamp(accent.B * 0.24, 18, 74));
        }
        catch
        {
            _coverAccent = null;
            _coverBase = null;
        }
    }

    // —— 主题与自动反色 ——

    private void ApplyTransparentTone(bool useLightText)
    {
        _usesLightText = useLightText;
        if (_config.Theme == "透明") ApplyTheme();
    }

    private void ApplyTheme()
    {
        var appTheme = _context.GetThemePalette();
        var themeAccent = appTheme is not null
            ? ParseHexOrDefault(appTheme.Accent, DarkAccent)
            : ParseHexOrDefault(_context.GetThemeAccent(), DarkAccent);

        var accent = _config.AccentFromCover && _coverAccent is { } ca
            ? ca
            : _config.Theme == "跟随程序主题"
                ? themeAccent
                : _config.Theme == "浅色" ? LightAccent : DarkAccent;

        _palette = _config.Theme switch
        {
            "跟随程序主题" => CardPalette.FromAppTheme(appTheme, accent),
            "浅色" => CardPalette.Light(accent),
            "透明" => _usesLightText
                ? CardPalette.TransparentLightText(accent, _config.ClickThrough && _config.Locked)
                : CardPalette.TransparentDarkText(accent, _config.ClickThrough && _config.Locked),
            "封面取色" => CardPalette.Cover(_coverBase ?? Color.FromArgb(0xE8, 0x18, 0x1A, 0x22), accent),
            _ => CardPalette.Dark(accent)
        };

        _card.Background = Paint(_palette.Background);
        _card.BorderBrush = Paint(_palette.Border);
        _artFrame.Background = Paint(_palette.ArtFrame);
        _artPlaceholder.Foreground = Paint(_palette.TextSecondary);

        _metaText.Foreground = Paint(_palette.TextSecondary);
        _metaRepeat.Foreground = Paint(_palette.TextSecondary);
        _timeText.Foreground = Paint(_palette.TextSecondary);
        _lyricBase.Foreground = Paint(_palette.TextDim);
        _lyricHighlight.Foreground = Paint(_palette.TextPrimary);
        _romanText.Foreground = Paint(_palette.TextRomanization);
        _transText.Foreground = Paint(_palette.TextTranslation);

        // 透明模式下按深浅底自动加柔影或纯白柔光晕，防止在浅色/复杂壁纸上发糊
        Effect? textEffect = _config.Theme == "透明"
            ? (_usesLightText ? TransparentDarkShadow : TransparentLightHalo)
            : null;
        _metaText.Effect = textEffect;
        _metaRepeat.Effect = textEffect;
        _timeText.Effect = textEffect;
        _lyricBase.Effect = textEffect;
        _lyricHighlight.Effect = textEffect;
        _romanText.Effect = textEffect;
        _transText.Effect = textEffect;

        var accentBrush = Paint(_palette.Accent);
        _pauseIcon.Fill = accentBrush;
        _playIcon.Fill = accentBrush;
        _idleFill.Background = accentBrush;
        _litStraightFill.Background = accentBrush;
        _waveLine.Stroke = accentBrush;
        _seekThumb.Fill = accentBrush;
        _spectrumBrush = accentBrush;
        _spectrumVisual?.ApplyForeground(_spectrumBrush, CardSpectrumTheme());

        var trackBrush = Paint(_palette.ProgressTrack);
        _idleTrack.Background = trackBrush;
        _litTrack.Background = trackBrush;
        _controlsDivider.Background = trackBrush;

        var primaryBrush = Paint(_palette.TextPrimary);
        foreach (var shape in _primaryIcons) shape.Fill = primaryBrush;

        var chipBrush = Paint(_palette.ChipForeground);
        foreach (var glyph in _chipIcons) glyph.Foreground = chipBrush;

        var chromeBorder = Paint(_palette.ChromeBorder);
        foreach (var chrome in _buttonChromes) chrome.BorderBrush = chromeBorder;

        var showBackdrop = _config.CoverBackdrop && _artImage.Source is not null &&
                           _config.Theme is "深色" or "封面取色";
        _backdropLayer.Opacity = showBackdrop ? 1 : 0;
    }

    private void CycleTheme()
    {
        var idx = Array.IndexOf(ThemeCycle, _config.Theme);
        var next = ThemeCycle[(idx + 1) % ThemeCycle.Length];
        _writeSetting("theme", next);
    }

    private IReadOnlyList<Int32Rect> ToneRegions()
    {
        var bounds = AdaptiveLyricsTone.PhysicalBounds(this);
        if (bounds.Width <= 0) return [];
        // 取卡片上沿与下沿两条细带，避开封面和文字。
        var h = Math.Max(4, Math.Min(10, bounds.Height / 12));
        return
        [
            new Int32Rect(bounds.X + 12, bounds.Y + 4, Math.Max(4, bounds.Width - 24), h),
            new Int32Rect(bounds.X + 12, bounds.Y + bounds.Height - h - 4, Math.Max(4, bounds.Width - 24), h)
        ];
    }

    // —— 拖动、右键与落点记忆 ——

    private void Card_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_config.Locked || e.Handled) return;

        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally
        {
            Remember();
            if (_config.Theme == "透明" && _config.AutoInverse) _toneWatcher.Refresh();
        }
    }

    private void Card_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_config.Locked) return;

        var menu = new ContextMenu();
        menu.Items.Add(MenuItem($"切换配色（当前：{_config.Theme}）", CycleTheme));
        menu.Items.Add(MenuItem(_config.WavyProgress ? "关闭波浪进度条" : "开启波浪进度条",
            () => _writeSetting("wavyProgress", _config.WavyProgress ? "false" : "true")));
        if (_config.Theme == "透明")
        {
            menu.Items.Add(MenuItem(_config.ClickThrough ? "关闭透明穿透" : "开启透明穿透",
                () => _writeSetting("clickThrough", _config.ClickThrough ? "false" : "true")));
        }

        menu.Items.Add(MenuItem(_config.PinToDesktop ? "取消固定于桌面" : "固定于桌面",
            () => _writeSetting("pinToDesktop", _config.PinToDesktop ? "false" : "true")));
        menu.Items.Add(MenuItem(_config.Locked ? "解锁位置" : "锁定位置",
            () => _writeSetting("locked", _config.Locked ? "false" : "true")));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("退出", () => _writeSetting("enabled", "false")));
        menu.PlacementTarget = this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void PlaceInitial()
    {
        var memory = ReadMemory();
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;

        if (memory is { Manual: true } &&
            memory.Left + Width > vLeft + 40 && memory.Left < vRight - 40 &&
            memory.Top + Height > vTop + 40 && memory.Top < vBottom - 40)
        {
            Left = memory.Left;
            Top = memory.Top;
            _placed = true;
            return;
        }

        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 24);
        Top = Math.Max(area.Top, area.Bottom - Height - 24);
        _placed = true;
    }

    private void Remember()
    {
        if (_closed || !_placed) return;

        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(MemoryPath)!);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(new CardWindowMemory(Left, Top, true)));
        }
        catch { }
    }

    private static CardWindowMemory? ReadMemory()
    {
        try
        {
            if (!File.Exists(MemoryPath)) return null;
            return JsonSerializer.Deserialize<CardWindowMemory>(File.ReadAllText(MemoryPath));
        }
        catch { return null; }
    }

    private void SetClickThrough(bool on)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        var style = GetWindowLong(handle, GwlExStyle);
        style = on ? style | WsExTransparent : style & ~WsExTransparent;
        SetWindowLong(handle, GwlExStyle, style);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        var extra = WsExToolWindow | WsExNoActivate;
        if (_config.Theme == "透明" && _config.ClickThrough && _config.Locked) extra |= WsExTransparent;
        SetWindowLong(handle, GwlExStyle, style | extra);
        _applyDesktopPin = PanelDesktopPin.Attach(this, () => _config.PinToDesktop);
    }

    private Action? _applyDesktopPin;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _idleTimer.Stop();
        _fallbackTimer.Stop();
        _toneWatcher.Dispose();
        Remember();
        base.OnClosed(e);
    }

    private static MenuItem MenuItem(string header, Action click)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => click();
        return item;
    }

    private static readonly DropShadowEffect TransparentDarkShadow = FrozenEffect(new DropShadowEffect
    {
        BlurRadius = 6,
        ShadowDepth = 1,
        Opacity = 0.72,
        Color = Colors.Black
    });

    private static readonly DropShadowEffect TransparentLightHalo = FrozenEffect(new DropShadowEffect
    {
        BlurRadius = 5,
        ShadowDepth = 0,
        Opacity = 0.92,
        Color = Colors.White
    });

    private static DropShadowEffect FrozenEffect(DropShadowEffect effect)
    {
        effect.Freeze();
        return effect;
    }

    private static Brush Paint(Color color) => Frozen(new SolidColorBrush(color));

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    private static Color ParseHexOrDefault(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c)
                return c;
        }
        catch { }
        return fallback;
    }

    private readonly record struct CardPalette(
        Color Background,
        Color Border,
        Color TextPrimary,
        Color TextSecondary,
        Color TextDim,
        Color TextRomanization,
        Color TextTranslation,
        Color Accent,
        Color ChromeBorder,
        Color ChromeHover,
        Color ChromePressed,
        Color ProgressTrack,
        Color ArtFrame,
        Color ChipForeground)
    {
        public static CardPalette Dark(Color accent) => new(
            Color.FromArgb(0xE6, 0x14, 0x14, 0x18), Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF), accent,
            Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));

        public static CardPalette Light(Color accent) => new(
            Color.FromArgb(0xF2, 0xF7, 0xF9, 0xFC), Color.FromArgb(0x1F, 0x00, 0x00, 0x00),
            Color.FromArgb(0xE6, 0x00, 0x00, 0x00), Color.FromArgb(0x8F, 0x00, 0x00, 0x00),
            Color.FromArgb(0x66, 0x00, 0x00, 0x00), Color.FromArgb(0x73, 0x00, 0x00, 0x00),
            Color.FromArgb(0x59, 0x00, 0x00, 0x00), accent,
            Color.FromArgb(0x26, 0x00, 0x00, 0x00), Color.FromArgb(0x14, 0x00, 0x00, 0x00),
            Color.FromArgb(0x26, 0x00, 0x00, 0x00), Color.FromArgb(0x26, 0x00, 0x00, 0x00),
            Color.FromArgb(0x14, 0x00, 0x00, 0x00), Color.FromArgb(0x99, 0x00, 0x00, 0x00));

        public static CardPalette Cover(Color baseBg, Color accent) =>
            Dark(accent) with { Background = baseBg };

        public static CardPalette FromAppTheme(ThemePalette? theme, Color accent)
        {
            if (theme is null) return Dark(accent);

            var panel = ParseHexOrDefault(theme.Panel, Color.FromRgb(0x19, 0x1B, 0x23));
            var border = ParseHexOrDefault(theme.Border, Color.FromRgb(0x2D, 0x30, 0x3C));
            var text = ParseHexOrDefault(theme.Text, Color.FromRgb(0xF1, 0xF1, 0xF5));
            var muted = ParseHexOrDefault(theme.Muted, Color.FromRgb(0x92, 0x95, 0xA3));

            var basePalette = theme.IsLight ? Light(accent) : Dark(accent);
            return basePalette with
            {
                Background = Color.FromArgb(theme.IsLight ? (byte)0xF0 : (byte)0xE8, panel.R, panel.G, panel.B),
                Border = Color.FromArgb(0x88, border.R, border.G, border.B),
                TextPrimary = text,
                TextSecondary = muted,
                TextDim = Color.FromArgb(0x88, muted.R, muted.G, muted.B),
                TextRomanization = Color.FromArgb(0xB8, muted.R, muted.G, muted.B),
                TextTranslation = Color.FromArgb(0x99, muted.R, muted.G, muted.B)
            };
        }

        public static CardPalette TransparentLightText(Color accent, bool passThrough) =>
            Dark(accent) with
            {
                Background = passThrough ? Colors.Transparent : Color.FromArgb(0x01, 0x00, 0x00, 0x00),
                Border = Colors.Transparent
            };

        public static CardPalette TransparentDarkText(Color accent, bool passThrough) => new(
            passThrough ? Colors.Transparent : Color.FromArgb(0x01, 0x00, 0x00, 0x00), Colors.Transparent,
            Color.FromArgb(0xF5, 0x0D, 0x0F, 0x14), Color.FromArgb(0xE0, 0x14, 0x18, 0x22),
            Color.FromArgb(0xAD, 0x1B, 0x20, 0x2C), Color.FromArgb(0xCC, 0x14, 0x18, 0x22),
            Color.FromArgb(0xBF, 0x14, 0x18, 0x22), accent,
            Color.FromArgb(0x59, 0x00, 0x00, 0x00), Color.FromArgb(0x1F, 0x00, 0x00, 0x00),
            Color.FromArgb(0x33, 0x00, 0x00, 0x00), Color.FromArgb(0x4D, 0x00, 0x00, 0x00),
            Color.FromArgb(0x40, 0x00, 0x00, 0x00), Color.FromArgb(0xE6, 0x00, 0x00, 0x00));
    }
}
