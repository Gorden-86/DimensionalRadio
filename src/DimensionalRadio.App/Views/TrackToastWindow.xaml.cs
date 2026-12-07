using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 原创灵动岛切歌通知窗：
/// - 真实宽高变形（小胶囊 → 左右上下丝滑展开为全宽胶囊，文字不缩放不变形）；
/// - 显式圆角几何裁剪，零圆角毛边；
/// - 连续切歌自动停止画线并保持展示，等用户稳定 0.85 秒后再重新顺时针画圈倒计时；
/// - 支持封面与作品信息异步到账后原地无缝刷新。
/// </summary>
public partial class TrackToastWindow : Window
{
    private enum ToastPhase
    {
        Hidden,
        Expanding,
        Settling,
        Drawing,
        Collapsing
    }

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    private const double CollapsedWidth = 96;
    private const double CollapsedHeight = 36;
    private const double CollapsedRadius = 18;
    private const double ExpandedWidth = 368;
    private const double ExpandedHeight = 74;
    private const double ExpandedRadius = 22;
    private const double RingStroke = 2.2;

    private const double ExpandSeconds = 0.30;
    private const double CollapseSeconds = 0.24;
    private const double RapidSwitchSettleSeconds = 0.85;

    private static readonly double PerimeterDashUnits =
        (2.0 * (ExpandedWidth - 2 * ExpandedRadius)
         + 2.0 * (ExpandedHeight - 2 * ExpandedRadius)
         + 2.0 * Math.PI * ExpandedRadius) / RingStroke;

    private static readonly IEasingFunction HoverEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly Action _onOpenNowPlaying;
    private readonly Action? _onPrevious;
    private readonly Action? _onPlayPause;
    private readonly Action? _onNext;
    private readonly Func<Span<float>, bool>? _readSpectrum;
    private readonly DispatcherTimer _frameTimer;
    private readonly Border[] _waveBars;
    private readonly float[] _spectrumBuf = new float[5];

    private ToastPhase _phase = ToastPhase.Hidden;
    private double _phaseElapsed;
    private double _settleTarget;
    private double _durationSeconds = 4.0;
    private TrackToastPosition _position = TrackToastPosition.TopCenter;
    private TrackToastHoverMode _hoverMode = TrackToastHoverMode.ShowControls;
    private int _monitorIndex;
    private double _hiddenOffsetY = -16;
    private bool _avoidTopConsole;
    private bool _avoidBottomConsole;
    private bool _hovered;
    private bool _isPlaying = true;
    private DateTime _lastTickUtc;

    private double _animStartW;
    private double _animStartH;
    private double _animStartR;
    private double _animStartY;
    private double _animStartOpacity;

    public TrackToastWindow(
        Action onOpenNowPlaying,
        Func<Span<float>, bool>? readSpectrum = null,
        Action? onPrevious = null,
        Action? onPlayPause = null,
        Action? onNext = null)
    {
        InitializeComponent();
        _onOpenNowPlaying = onOpenNowPlaying;
        _readSpectrum = readSpectrum;
        _onPrevious = onPrevious;
        _onPlayPause = onPlayPause;
        _onNext = onNext;
        _waveBars = [WaveBar0, WaveBar1, WaveBar2, WaveBar3, WaveBar4];

        ProgressRing.StrokeDashArray = [PerimeterDashUnits, PerimeterDashUnits];
        ProgressRing.StrokeDashOffset = PerimeterDashUnits;

        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _frameTimer.Tick += OnFrameTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle);
        SetWindowLongPtr(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
    }

    /// <summary>切歌时展示或原地续命更新通知。</summary>
    public void ShowTrack(
        string title,
        string artist,
        string? badgeText,
        byte[]? artworkBytes,
        Color accent,
        double durationSeconds,
        bool avoidTopConsole = false,
        bool isPlaying = true,
        TrackToastPosition position = TrackToastPosition.TopCenter,
        TrackToastHoverMode hoverMode = TrackToastHoverMode.ShowControls,
        int monitorIndex = 0,
        bool avoidBottomConsole = false)
    {
        _durationSeconds = Math.Clamp(durationSeconds, 1.5, 15.0);
        _avoidTopConsole = avoidTopConsole;
        _avoidBottomConsole = avoidBottomConsole;
        _position = position;
        _hoverMode = hoverMode;
        _monitorIndex = monitorIndex;
        ApplyVisualContent(title, artist, badgeText, artworkBytes, accent, isPlaying);

        AnchorToScreen(position, monitorIndex);
        _lastTickUtc = DateTime.UtcNow;

        if (!IsVisible || _phase == ToastPhase.Hidden)
        {
            _hovered = false;
            TrackInfoPanel.BeginAnimation(OpacityProperty, null);
            TrackInfoSlide.BeginAnimation(TranslateTransform.YProperty, null);
            ControlsPanel.BeginAnimation(OpacityProperty, null);
            ControlsSlide.BeginAnimation(TranslateTransform.YProperty, null);
            TrackInfoPanel.Opacity = 1;
            TrackInfoSlide.Y = 0;
            ControlsPanel.Opacity = 0;
            ControlsSlide.Y = 6;
            ControlsPanel.IsHitTestVisible = false;

            ApplyGeometry(CollapsedWidth, CollapsedHeight, CollapsedRadius, _hiddenOffsetY, 0);
            InnerContent.Opacity = 0;
            ProgressRing.Opacity = 0;
            ProgressRing.StrokeDashOffset = PerimeterDashUnits;

            CaptureAnimStart();
            _phase = ToastPhase.Expanding;
            _phaseElapsed = 0;
            _settleTarget = 0; // 首次单曲展开完成后立即开始画线
            Show();
        }
        else if (_phase == ToastPhase.Collapsing)
        {
            // 正在退场时用户又切歌：丝滑逆转重新展开，进入稳定期
            CaptureAnimStart();
            ProgressRing.Opacity = 0;
            ProgressRing.StrokeDashOffset = PerimeterDashUnits;
            _phase = ToastPhase.Expanding;
            _phaseElapsed = 0;
            _settleTarget = RapidSwitchSettleSeconds;
        }
        else
        {
            // 连续切歌：立刻停止并清空画线，保持展开继续显示，等用户停手稳定后再重新画线退场
            ProgressRing.Opacity = 0;
            ProgressRing.StrokeDashOffset = PerimeterDashUnits;
            if (_phase != ToastPhase.Expanding)
            {
                _phase = ToastPhase.Settling;
                _phaseElapsed = 0;
            }
            _settleTarget = RapidSwitchSettleSeconds;
        }

        if (!_frameTimer.IsEnabled) _frameTimer.Start();
    }

    /// <summary>同一首歌的封面、场景名、播放态或顶部回避状态变化时，无缝原地更新，不打断动画与倒计时。</summary>
    public void UpdateMetadata(string title, string artist, string? badgeText, byte[]? artworkBytes, Color accent, bool avoidTopConsole = false, bool isPlaying = true)
    {
        if (!IsVisible || _phase == ToastPhase.Hidden) return;
        if (_avoidTopConsole != avoidTopConsole)
        {
            _avoidTopConsole = avoidTopConsole;
            AnchorToScreen(_position, _monitorIndex);
        }
        ApplyVisualContent(title, artist, badgeText, artworkBytes, accent, isPlaying);
    }

    public void DismissImmediately()
    {
        _frameTimer.Stop();
        _phase = ToastPhase.Hidden;
        if (IsVisible) Hide();
    }

    private void ApplyVisualContent(string title, string artist, string? workName, byte[]? artworkBytes, Color accent, bool isPlaying)
    {
        _isPlaying = isPlaying;
        UpdatePlayPauseGlyph();
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "未知曲目" : title;
        ArtistText.Text = string.IsNullOrWhiteSpace(artist) ? "未知歌手" : artist;

        if (!string.IsNullOrWhiteSpace(workName))
        {
            WorkBadge.Visibility = Visibility.Visible;
            WorkBadge.Background = new SolidColorBrush(Color.FromArgb(0x36, accent.R, accent.G, accent.B));
            WorkText.Foreground = new SolidColorBrush(BrightenColor(accent));
            WorkText.Text = workName;
        }
        else
        {
            WorkBadge.Visibility = Visibility.Collapsed;
        }

        var cover = ArtworkImage.Create(artworkBytes);
        CoverImage.Source = cover;
        CoverFallback.Visibility = cover is null ? Visibility.Visible : Visibility.Collapsed;

        var accentBrush = new SolidColorBrush(accent);
        accentBrush.Freeze();
        AmbientGlow.Background = accentBrush;
        ProgressRing.Stroke = accentBrush;
        PlayPauseButton.Background = new SolidColorBrush(Color.FromArgb(0xCC, accent.R, accent.G, accent.B));
        RingGlow.Color = accent;
        foreach (var bar in _waveBars)
            bar.Background = accentBrush;
    }

    private void UpdatePlayPauseGlyph()
    {
        var key = _isPlaying ? "IconPauseGeometry" : "IconPlayGeometry";
        if (TryFindResource(key) is Geometry geo) PlayPauseIcon.Data = geo;
        PlayPauseIcon.Margin = _isPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);
    }

    private void AnchorToScreen(TrackToastPosition position, int monitorIndex)
    {
        var area = ResolveMonitorWorkAreaDip(monitorIndex);
        // 窗口外层 Grid 已自带四周阴影留白（左右 24 / 上 14 / 下 26），直接贴齐工作区边缘即有舒适视觉边距。
        var isBottom = position is TrackToastPosition.BottomLeft or TrackToastPosition.BottomCenter or TrackToastPosition.BottomRight;
        _hiddenOffsetY = isBottom ? 16.0 : -16.0;

        IslandHost.VerticalAlignment = isBottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        IslandHost.HorizontalAlignment = position switch
        {
            TrackToastPosition.TopLeft or TrackToastPosition.BottomLeft => HorizontalAlignment.Left,
            TrackToastPosition.TopRight or TrackToastPosition.BottomRight => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        };

        Left = position switch
        {
            TrackToastPosition.TopLeft or TrackToastPosition.BottomLeft => Math.Round(area.Left),
            TrackToastPosition.TopRight or TrackToastPosition.BottomRight => Math.Round(area.Right - Width),
            _ => Math.Round(area.Left + (area.Width - Width) / 2.0)
        };

        Top = position switch
        {
            TrackToastPosition.BottomLeft or TrackToastPosition.BottomRight => Math.Round(area.Bottom - Height),
            TrackToastPosition.BottomCenter => Math.Round(area.Bottom - Height - (_avoidBottomConsole && monitorIndex == 0 ? 22.0 : 0.0)),
            TrackToastPosition.TopLeft or TrackToastPosition.TopRight => Math.Round(area.Top + 4.0),
            _ => Math.Round(area.Top + (_avoidTopConsole && monitorIndex == 0 ? 34.0 : 4.0))
        };
    }

    private Rect ResolveMonitorWorkAreaDip(int monitorIndex)
    {
        if (monitorIndex <= 0) return SystemParameters.WorkArea;

        var monitor = Monitors.Of(monitorIndex);
        if (monitor.Index == 0) return SystemParameters.WorkArea;

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var left = monitor.Left / scaleX;
        var top = monitor.Top / scaleY;
        var width = monitor.Width / scaleX;
        var height = Math.Max(120, monitor.Height / scaleY - 40.0);
        return new Rect(left, top, width, height);
    }

    private void CaptureAnimStart()
    {
        _animStartW = IslandHost.Width;
        _animStartH = IslandHost.Height;
        _animStartR = IslandBody.CornerRadius.TopLeft;
        _animStartY = IslandMove.Y;
        _animStartOpacity = IslandHost.Opacity;
    }

    private void ApplyGeometry(double w, double h, double radius, double y, double opacity)
    {
        IslandHost.Width = w;
        IslandHost.Height = h;
        IslandHost.Opacity = opacity;
        IslandMove.Y = y;

        IslandBody.CornerRadius = new CornerRadius(radius);
        ContentClip.Rect = new Rect(0, 0, Math.Max(0, w - 2), Math.Max(0, h - 2));
        ContentClip.RadiusX = Math.Max(0, radius - 1);
        ContentClip.RadiusY = Math.Max(0, radius - 1);
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.005, 0.08);
        _lastTickUtc = now;

        // 迷你 5 柱声波实时律动
        var hasAudio = _readSpectrum is not null && _readSpectrum(_spectrumBuf);
        var phase = now.TimeOfDay.TotalSeconds * 5.2;
        for (var i = 0; i < _waveBars.Length; i++)
        {
            var level = hasAudio
                ? Math.Clamp(_spectrumBuf[i] * 1.35, 0.12, 1.0)
                : 0.22 + 0.36 * (0.5 + 0.5 * Math.Sin(phase + i * 0.95));
            var targetH = 4.0 + level * 16.0;
            _waveBars[i].Height += (targetH - _waveBars[i].Height) * 0.32;
        }

        switch (_phase)
        {
            case ToastPhase.Expanding:
            {
                _phaseElapsed += dt;
                var t = Math.Clamp(_phaseElapsed / ExpandSeconds, 0.0, 1.0);
                // 苹果灵动岛阻尼曲线：先快后极柔和落定
                var ease = EaseOutExpo(t);
                var w = Lerp(_animStartW, ExpandedWidth, ease);
                var h = Lerp(_animStartH, ExpandedHeight, ease);
                var r = Lerp(_animStartR, ExpandedRadius, ease);
                var y = Lerp(_animStartY, 0, ease);
                var op = Lerp(_animStartOpacity, 1.0, Math.Min(1.0, t * 2.2));
                ApplyGeometry(w, h, r, y, op);

                // 胶囊拉宽到一半后再柔顺淡入文字内容，避免被边裁剪生硬露出
                var contentT = Math.Clamp((t - 0.28) / 0.72, 0.0, 1.0);
                InnerContent.Opacity = EaseOutCubic(contentT);

                if (t >= 1.0)
                {
                    ApplyGeometry(ExpandedWidth, ExpandedHeight, ExpandedRadius, 0, 1.0);
                    InnerContent.Opacity = 1.0;
                    _phaseElapsed = 0;
                    _phase = _settleTarget > 0 ? ToastPhase.Settling : ToastPhase.Drawing;
                    if (_phase == ToastPhase.Drawing)
                    {
                        ProgressRing.StrokeDashOffset = PerimeterDashUnits;
                        ProgressRing.Opacity = 1.0;
                    }
                }
                break;
            }

            case ToastPhase.Settling:
            {
                if (_hovered) return;
                _phaseElapsed += dt;
                if (_phaseElapsed >= _settleTarget)
                {
                    _settleTarget = 0;
                    _phaseElapsed = 0;
                    _phase = ToastPhase.Drawing;
                    ProgressRing.StrokeDashOffset = PerimeterDashUnits;
                    ProgressRing.Opacity = 1.0;
                }
                break;
            }

            case ToastPhase.Drawing:
            {
                if (_hovered) return;
                _phaseElapsed += dt;
                var progress = Math.Clamp(_phaseElapsed / _durationSeconds, 0.0, 1.0);
                ProgressRing.StrokeDashOffset = PerimeterDashUnits * (1.0 - progress);
                if (progress >= 1.0)
                    BeginCollapse();
                break;
            }

            case ToastPhase.Collapsing:
            {
                _phaseElapsed += dt;
                var t = Math.Clamp(_phaseElapsed / CollapseSeconds, 0.0, 1.0);
                var ease = EaseInOutCubic(t);

                // 文字和描边先快速柔和淡出，再缩回小胶囊上收
                var fadeContent = Math.Clamp(1.0 - t * 2.4, 0.0, 1.0);
                InnerContent.Opacity = fadeContent;
                ProgressRing.Opacity = fadeContent;

                var w = Lerp(_animStartW, CollapsedWidth, ease);
                var h = Lerp(_animStartH, CollapsedHeight, ease);
                var r = Lerp(_animStartR, CollapsedRadius, ease);
                var y = Lerp(_animStartY, _hiddenOffsetY, ease);
                var op = Math.Clamp(1.0 - Math.Max(0, (t - 0.35) / 0.65), 0.0, 1.0);
                ApplyGeometry(w, h, r, y, op);

                if (t >= 1.0)
                {
                    _frameTimer.Stop();
                    _phase = ToastPhase.Hidden;
                    Hide();
                }
                break;
            }
        }
    }

    private void BeginCollapse()
    {
        if (_phase is ToastPhase.Collapsing or ToastPhase.Hidden) return;
        CaptureAnimStart();
        _phase = ToastPhase.Collapsing;
        _phaseElapsed = 0;
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        _hovered = true;
        if (_hoverMode == TrackToastHoverMode.ShowControls)
            AnimateHoverMode(showControls: true);
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _hovered = false;
        _lastTickUtc = DateTime.UtcNow;
        if (_hoverMode == TrackToastHoverMode.ShowControls)
            AnimateHoverMode(showControls: false);
    }

    /// <summary>悬停时丝滑把歌名/歌手淡出并切出播控器，移出后切回歌曲信息。</summary>
    private void AnimateHoverMode(bool showControls)
    {
        var duration = TimeSpan.FromMilliseconds(180);
        ControlsPanel.IsHitTestVisible = showControls;

        TrackInfoPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(showControls ? 0 : 1, duration) { EasingFunction = HoverEase });
        TrackInfoSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(showControls ? -6 : 0, duration) { EasingFunction = HoverEase });

        ControlsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(showControls ? 1 : 0, duration) { EasingFunction = HoverEase });
        ControlsSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(showControls ? 0 : 6, duration) { EasingFunction = HoverEase });
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onPrevious?.Invoke();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isPlaying = !_isPlaying;
        UpdatePlayPauseGlyph();
        _onPlayPause?.Invoke();
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onNext?.Invoke();
    }

    private void OnControlMouseUp(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        BeginCollapse();
        _onOpenNowPlaying();
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e) => BeginCollapse();

    protected override void OnClosed(EventArgs e)
    {
        _frameTimer.Stop();
        base.OnClosed(e);
    }

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;
    private static double EaseOutExpo(double t) => t >= 1.0 ? 1.0 : 1.0 - Math.Pow(2.0, -8.0 * t);
    private static double EaseOutCubic(double t) => 1.0 - Math.Pow(1.0 - t, 3.0);
    private static double EaseInOutCubic(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static Color BrightenColor(Color c) => Color.FromRgb(
        (byte)Math.Min(255, c.R + 48),
        (byte)Math.Min(255, c.G + 48),
        (byte)Math.Min(255, c.B + 48));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
