using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 桌面壁纸进度悬浮胶囊：收起时是一条极简小横杠，悬停展开成毛玻璃控制台，
/// 可拖动壁纸画面进度、微调 ±0.5s 或一键恢复自动同步。不进任务栏、不抢焦点。
/// </summary>
public partial class WallpaperConsoleWindow : Window
{
    private const double ShellPaddingY = 16;
    private const double ExpandedWidth = 408;
    private const double ExpandedHeight = 110;
    private const double CollapsedWidth = 52;
    private const double CollapsedHeight = 14;
    private const double CollapsedRadius = 7;
    private const double ExpandedRadius = 16;

    private const double EdgeGap = 6;
    private const double AnimationSeconds = 0.2;
    private const double DimOpacity = 0.42;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(16);

    private static readonly Brush AutoBadgeBg = FrozenBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush AutoBadgeFg = FrozenBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    private const int WmNcHitTest = 0x0084;
    private const int HtClient = 1;
    private const int HtTransparent = -1;

    private static readonly string GuideFlagPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "wallpaper-console-guided.flag");

    /// <summary>设置环境变量 DIMRADIO_WALLPAPER_GUIDE=1 时强制常驻显示引导气泡，方便预览样式与位置。</summary>
    private static bool ForceGuidePreview =>
        string.Equals(Environment.GetEnvironmentVariable("DIMRADIO_WALLPAPER_GUIDE"), "1", StringComparison.Ordinal);

    private readonly RadioRuntime _runtime;
    private readonly DispatcherTimer _refresh;
    private readonly DispatcherTimer _collapseDelay;
    private readonly DispatcherTimer _dimDelay;
    private readonly DispatcherTimer _guideHideDelay;
    private readonly DispatcherTimer _animation;

    private bool _expanded;
    private bool _dockedTop;
    private bool _seeking;
    private double _lastDuration;

    private double _fromWidth;
    private double _fromHeight;
    private double _fromRadius;
    private double _toWidth;
    private double _toHeight;
    private double _toRadius;
    private double _elapsed;

    public WallpaperConsoleWindow(RadioRuntime runtime)
    {
        InitializeComponent();

        _runtime = runtime;

        // 250 毫秒读一次就够了，太快只是白折腾 mpv 的属性锁。
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _refresh.Tick += (_, _) => RefreshNumbers();

        // 鼠标离开后留一小段缓冲再收起，避免边缘抖动闪来闪去。
        _collapseDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _collapseDelay.Tick += (_, _) =>
        {
            _collapseDelay.Stop();
            if (!IsMouseOver) Collapse();
        };

        // 刚出现时亮一下让人知道它在这儿，闲下来就淡下去不抢视线。
        _dimDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _dimDelay.Tick += (_, _) =>
        {
            _dimDelay.Stop();
            if (_expanded || IsMouseOver) return;

            FadeTo(DimOpacity);
        };

        _guideHideDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _guideHideDelay.Tick += (_, _) =>
        {
            _guideHideDelay.Stop();
            HideGuideBubble();
        };

        _animation = new DispatcherTimer { Interval = FrameInterval };
        _animation.Tick += (_, _) => Animate();

        Loaded += (_, _) =>
        {
            Anchor();
            _refresh.Start();
            RefreshNumbers();
            _dimDelay.Start();
            TryShowFirstTimeGuide();
        };
    }

    /// <summary>有新壁纸了，亮一下提醒用户。</summary>
    public void Pulse()
    {
        Brighten();
        if (!_expanded) _dimDelay.Start();
        TryShowFirstTimeGuide();
    }

    private void TryShowFirstTimeGuide()
    {
        if (_expanded) return;

        var preview = ForceGuidePreview;
        if (!preview && File.Exists(GuideFlagPath)) return;

        if (!preview)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(GuideFlagPath)!);
                File.WriteAllText(GuideFlagPath, DateTime.Now.ToString("O"));
            }
            catch
            {
                // 写入失败也不阻断展示
            }
        }

        UpdateGuidePosition();
        GuideBubble.Visibility = Visibility.Visible;
        RadioLog.Info($"[壁纸进度] 显示引导气泡（贴顶={_dockedTop}, 预览={preview}, 坐标=({Left:0},{Top:0})）");
        GuideBubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        _guideHideDelay.Stop();
        if (!preview) _guideHideDelay.Start();
    }

    private void HideGuideBubble()
    {
        if (GuideBubble.Visibility != Visibility.Visible) return;
        _guideHideDelay.Stop();
        var fade = new DoubleAnimation(GuideBubble.Opacity, 0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) => GuideBubble.Visibility = Visibility.Collapsed;
        GuideBubble.BeginAnimation(OpacityProperty, fade);
    }

    private void UpdateGuidePosition()
    {
        GuideBubble.VerticalAlignment = _dockedTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        GuideBubble.Margin = _dockedTop ? new Thickness(258, -7, 0, 0) : new Thickness(258, 0, 0, -7);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 工具窗口 + 不激活：不占任务栏，点按钮也不会把焦点从别的窗口抢走。
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle);
        SetWindowLongPtr(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);

        if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(HitTest);
    }

    protected override void OnClosed(EventArgs e)
    {
        _animation.Stop();
        _refresh.Stop();
        _collapseDelay.Stop();
        _dimDelay.Stop();
        _guideHideDelay.Stop();

        base.OnClosed(e);
    }

    /// <summary>桌面歌词开着就让到顶部，把任务栏上方腾出来；关着就贴底。</summary>
    public void DockAboveLyrics(bool above)
    {
        if (above == _dockedTop) return;

        _dockedTop = above;
        Shell.VerticalAlignment = above ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        UpdateGuidePosition();
        Anchor();
    }

    private void Anchor()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = _dockedTop ? area.Top + EdgeGap : area.Bottom - Height - EdgeGap;
    }

    /// <summary>窗口比收起态的胶囊大得多，Shell 之外的透明区域一律穿透，不挡桌面点击。</summary>
    private IntPtr HitTest(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmNcHitTest) return IntPtr.Zero;

        var packed = lParam.ToInt32();
        var screen = new Point((short)(packed & 0xFFFF), (short)(packed >> 16));
        var local = PointFromScreen(screen);

        var width = Shell.ActualWidth;
        var height = Shell.ActualHeight;

        if (width > 0 && height > 0)
        {
            var left = (ActualWidth - width) / 2;
            var top = _dockedTop ? ShellPaddingY : ActualHeight - ShellPaddingY - height;

            if (local.X >= left && local.X <= left + width && local.Y >= top && local.Y <= top + height)
                return new IntPtr(HtClient);
        }

        handled = true;
        return new IntPtr(HtTransparent);
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        _collapseDelay.Stop();
        _dimDelay.Stop();
        Brighten();
        Expand();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e) => _collapseDelay.Start();

    private void Expand()
    {
        if (_expanded) return;

        _expanded = true;
        HideGuideBubble();
        Console.Visibility = Visibility.Visible;
        IdlePill.Visibility = Visibility.Collapsed;

        AnimateTo(ExpandedWidth, ExpandedHeight, ExpandedRadius);
    }

    private void Collapse()
    {
        if (!_expanded) return;

        _expanded = false;
        AnimateTo(CollapsedWidth, CollapsedHeight, CollapsedRadius);
    }

    private void AnimateTo(double width, double height, double radius)
    {
        _fromWidth = Shell.Width;
        _fromHeight = Shell.Height;
        _fromRadius = Shell.CornerRadius.TopLeft;
        _toWidth = width;
        _toHeight = height;
        _toRadius = radius;
        _elapsed = 0;

        _animation.Start();
    }

    private void Animate()
    {
        _elapsed = Math.Min(_elapsed + FrameInterval.TotalSeconds, AnimationSeconds);

        var t = _elapsed / AnimationSeconds;
        var eased = 1 - Math.Pow(1 - t, 3);

        Shell.Width = _fromWidth + (_toWidth - _fromWidth) * eased;
        Shell.Height = _fromHeight + (_toHeight - _fromHeight) * eased;
        Shell.CornerRadius = new CornerRadius(_fromRadius + (_toRadius - _fromRadius) * eased);

        if (_elapsed < AnimationSeconds) return;

        _animation.Stop();

        if (!_expanded)
        {
            Console.Visibility = Visibility.Collapsed;
            IdlePill.Visibility = Visibility.Visible;
            _dimDelay.Interval = TimeSpan.FromSeconds(3);
            _dimDelay.Start();
            if (ForceGuidePreview) TryShowFirstTimeGuide();
        }
    }

    private void Brighten()
    {
        Shell.BeginAnimation(OpacityProperty, null);
        Shell.Opacity = 1;
    }

    private void FadeTo(double opacity)
    {
        Shell.BeginAnimation(OpacityProperty,
            new DoubleAnimation(Shell.Opacity, opacity, TimeSpan.FromMilliseconds(500)));
    }

    private void RefreshNumbers()
    {
        if (!IsVisible) return;

        var state = _runtime.ReadWallpaperConsole();
        if (state is null)
        {
            _lastDuration = 0;
            TimeText.Text = "--:-- / --:--";
            OffsetText.Text = "未播放";
            OffsetBadge.Background = AutoBadgeBg;
            OffsetText.Foreground = AutoBadgeFg;
            ResetButton.Visibility = Visibility.Collapsed;
            SeekSlider.IsEnabled = false;
            return;
        }

        _lastDuration = state.DurationSeconds;
        SeekSlider.IsEnabled = true;
        SeekSlider.Maximum = state.DurationSeconds;

        if (!_seeking)
        {
            SeekSlider.Value = state.PositionSeconds;
            TimeText.Text = $"{Format(state.PositionSeconds)} / {Format(state.DurationSeconds)}";
        }

        if (state.HasManualOffset)
        {
            OffsetText.Text = $"偏移 {state.OffsetSeconds:+0.0;-0.0}s";
            OffsetBadge.Background = TryFindResource("AccentSoftBrush") as Brush ?? AutoBadgeBg;
            OffsetText.Foreground = TryFindResource("AccentBrush") as Brush ?? AutoBadgeFg;
            ResetButton.Visibility = Visibility.Visible;
        }
        else
        {
            OffsetText.Text = "自动同步";
            OffsetBadge.Background = AutoBadgeBg;
            OffsetText.Foreground = AutoBadgeFg;
            ResetButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void RewindClicked(object sender, RoutedEventArgs e)
    {
        if (await _runtime.NudgeWallpaperAsync(-0.5)) RefreshNumbers();
    }

    private async void ForwardClicked(object sender, RoutedEventArgs e)
    {
        if (await _runtime.NudgeWallpaperAsync(0.5)) RefreshNumbers();
    }

    private async void ResetClicked(object sender, RoutedEventArgs e)
    {
        if (await _runtime.ResetWallpaperOffsetAsync()) RefreshNumbers();
    }

    private void OnSeekStart(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_seeking && _lastDuration > 0)
            TimeText.Text = $"{Format(e.NewValue)} / {Format(_lastDuration)}";
    }

    private async void OnSeekEnd(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;

        // 松手才真的跳，拖动过程里不反复打扰 mpv。
        if (await _runtime.SeekWallpaperToAsync(SeekSlider.Value)) RefreshNumbers();
    }

    private static string Format(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));

        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
