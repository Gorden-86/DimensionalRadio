using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;
using Microsoft.Win32;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 画质对比弹窗：左侧原画、右侧增强，支持拖动中间分割线实时对比，
/// 并在底部直接切换 RTX VSR / Intel VSR / SDR 转 HDR / NIS 锐化 / 画面去色带。
/// </summary>
public partial class QualityCompareWindow : Window
{
    private static readonly string[] VideoExtensions = [".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v"];
    private static Task _pendingCleanup = Task.CompletedTask;

    public static Task WaitPendingCleanupAsync() => _pendingCleanup;

    private sealed record LocalVideoItem(string Name, string FullPath)
    {
        public override string ToString() => Name;
    }

    private readonly RadioRuntime _runtime;
    private readonly Action<MpvQualityOptions> _onApply;
    private readonly string _mpvDllPath;
    private readonly DispatcherTimer _timer;
    private readonly List<LocalVideoItem> _videos = [];

    private IntPtr _leftHwnd;
    private IntPtr _rightHwnd;
    private MpvPreviewPlayer? _leftPlayer;
    private MpvPreviewPlayer? _rightPlayer;

    private string? _currentVideoPath;
    private bool _muted = true;
    private bool _paused;
    private bool _seeking;
    private bool _suppressChecks;
    private bool _rebuildingRight;
    private bool _closingAsync;
    private int _reloadSerial;

    // 透明跟随浮窗：画分割线、圆形拖动手柄和左右角标，避开 WPF Airspace 遮挡。
    private Window? _overlay;
    private Canvas? _overlayCanvas;
    private Border? _leftBadge;
    private Border? _rightBadge;
    private TextBlock? _rightBadgeText;
    private Rectangle? _dividerLine;
    private Border? _dividerHandle;
    private TextBlock? _emptyHintText;
    private bool _draggingSplit;
    private double _splitRatio = 0.5;
    private bool _isFullscreen;
    private WindowState _stateBeforeFullscreen = WindowState.Normal;
    private ResizeMode _resizeBeforeFullscreen = ResizeMode.CanResize;
    private bool _topmostBeforeFullscreen;
    private Rect _boundsBeforeFullscreen;

    public QualityCompareWindow(RadioRuntime runtime, Action<MpvQualityOptions> onApply)
    {
        _runtime = runtime;
        _onApply = onApply;
        _mpvDllPath = MpvLibrary.ResolvePath();

        InitializeComponent();

        var caps = GpuCapabilities.Current;
        var initial = MpvQualityOptions.FromSettings(runtime.Settings);
        _suppressChecks = true;
        VsrCheck.IsChecked = caps.SupportsNvidiaVsr && initial.EnableVsr;
        IntelVsrCheck.IsChecked = caps.SupportsIntelVsr && initial.EnableIntelVsr;
        FsrCheck.IsChecked = initial.EnableFsr;
        Anime4KCheck.IsChecked = initial.EnableAnime4K;
        RtxHdrCheck.IsChecked = caps.SupportsNvidiaRtxHdr && initial.EnableRtxHdr;
        NisCheck.IsChecked = initial.EnableNis;
        DebandCheck.IsChecked = initial.EnableDeband;
        _suppressChecks = false;

        if (!caps.SupportsNvidiaVsr)
        {
            VsrPanel.IsEnabled = false;
            VsrPanel.Opacity = 0.45;
        }
        if (!caps.SupportsNvidiaRtxHdr)
        {
            RtxHdrPanel.IsEnabled = false;
            RtxHdrPanel.Opacity = 0.45;
        }
        if (!caps.SupportsIntelVsr)
        {
            IntelVsrPanel.IsEnabled = false;
            IntelVsrPanel.Opacity = 0.45;
        }

        LoadLocalVideoList();

        CompareHost.HandlesCreated += OnHandlesCreated;

        Loaded += (_, _) =>
        {
            CreateOverlay();
            SyncOverlayBounds();
            UpdateOverlayVisuals();
        };
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
                source.AddHook(WndProc);
        };
        LocationChanged += (_, _) => SyncOverlayBounds();
        SizeChanged += (_, _) => SyncOverlayBounds();
        StateChanged += (_, _) => SyncOverlayVisibility();
        ViewportBorder.SizeChanged += (_, _) => SyncOverlayBounds();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateProgressAndSync();
        _timer.Start();
    }

    private void LoadLocalVideoList()
    {
        _videos.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var videoDir = _runtime.Settings.VideoDirectory;
        if (Directory.Exists(videoDir))
        {
            try
            {
                var files = Directory.EnumerateFiles(videoDir)
                    .Where(IsVideoFile)
                    .OrderByDescending(File.GetLastWriteTimeUtc);

                foreach (var file in files)
                {
                    if (seen.Add(file))
                        _videos.Add(new LocalVideoItem(System.IO.Path.GetFileName(file), file));
                }
            }
            catch (IOException)
            {
            }
        }

        // 兜底把作品库里已绑定的本地视频也带上，哪怕不在默认下载目录里。
        foreach (var scene in _runtime.Library.GetScenes())
        {
            if (!string.IsNullOrWhiteSpace(scene.ResourcePath)
                && IsVideoFile(scene.ResourcePath)
                && File.Exists(scene.ResourcePath)
                && seen.Add(scene.ResourcePath))
            {
                _videos.Add(new LocalVideoItem(System.IO.Path.GetFileName(scene.ResourcePath), scene.ResourcePath));
            }
        }

        VideoCombo.ItemsSource = null;
        VideoCombo.ItemsSource = _videos;

        if (_videos.Count > 0)
        {
            VideoCombo.SelectedIndex = 0;
            _currentVideoPath = _videos[0].FullPath;
        }
        else
        {
            _currentVideoPath = null;
        }
    }

    private static bool IsVideoFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return !string.IsNullOrWhiteSpace(ext)
            && VideoExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
    }

    private void OnHandlesCreated(IntPtr leftHwnd, IntPtr rightHwnd)
    {
        _leftHwnd = leftHwnd;
        _rightHwnd = rightHwnd;

        if (!string.IsNullOrWhiteSpace(_currentVideoPath))
            _ = StartBothPlayersAsync(_currentVideoPath);
        else
            UpdateOverlayVisuals();
    }

    private MpvQualityOptions BuildCurrentQuality() => new(
        EnableVsr: VsrCheck.IsChecked == true,
        EnableRtxHdr: RtxHdrCheck.IsChecked == true,
        EnableNis: NisCheck.IsChecked == true,
        EnableIntelVsr: IntelVsrCheck.IsChecked == true,
        EnableDeband: DebandCheck.IsChecked == true,
        EnableFsr: FsrCheck.IsChecked == true,
        EnableAnime4K: Anime4KCheck.IsChecked == true);

    private string BuildQualitySummary(MpvQualityOptions q)
    {
        var tags = new List<string>();
        if (q.EnableVsr) tags.Add("RTX VSR");
        if (q.EnableIntelVsr) tags.Add("Intel VSR");
        if (q.EnableFsr) tags.Add("AMD FSR");
        if (q.EnableAnime4K) tags.Add("Anime4K");
        if (q.EnableRtxHdr) tags.Add("SDR 转 HDR");
        if (q.EnableNis) tags.Add("NIS 锐化");
        if (q.EnableDeband) tags.Add("画面去色带");
        return tags.Count > 0 ? string.Join(" · ", tags) : "未开启增强";
    }

    private async Task StartBothPlayersAsync(string videoPath)
    {
        if (_leftHwnd == IntPtr.Zero || _rightHwnd == IntPtr.Zero) return;

        var serial = ++_reloadSerial;
        _rebuildingRight = true;
        try
        {
            var oldLeft = _leftPlayer;
            var oldRight = _rightPlayer;
            _leftPlayer = null;
            _rightPlayer = null;

            if (oldLeft is not null || oldRight is not null)
            {
                await Task.Run(() =>
                {
                    oldLeft?.Dispose();
                    oldRight?.Dispose();
                });
            }

            if (serial != _reloadSerial || _closingAsync) return;

            var originalQuality = new MpvQualityOptions(false, false, false, false, false);
            var enhancedQuality = BuildCurrentQuality();
            var vol = _runtime.Settings.PreviewVolume;
            var muted = _muted;
            var leftHwnd = _leftHwnd;
            var rightHwnd = _rightHwnd;

            var newLeft = new MpvPreviewPlayer(_mpvDllPath, volume: 0, muted: true, speed: 1,
                quality: originalQuality, loop: true, logFileName: "mpv-compare-orig.log");
            var newRight = new MpvPreviewPlayer(_mpvDllPath, volume: vol, muted: muted, speed: 1,
                quality: enhancedQuality, loop: true, logFileName: "mpv-compare-fx.log");

            var ok = await Task.Run(() =>
                newLeft.Attach(leftHwnd) && newLeft.Play(videoPath)
                && newRight.Attach(rightHwnd) && newRight.Play(videoPath));

            if (serial != _reloadSerial || _closingAsync || !ok)
            {
                await Task.Run(() =>
                {
                    newLeft.Dispose();
                    newRight.Dispose();
                });
                if (serial == _reloadSerial && !_closingAsync && !ok)
                    SetEmptyHint("视频引擎启动失败或无法播放该视频");
                return;
            }

            _leftPlayer = newLeft;
            _rightPlayer = newRight;
            _paused = false;
            SetPlayingIcon(true);
            SetEmptyHint(null);
            UpdateOverlayVisuals();
        }
        finally
        {
            if (serial == _reloadSerial) _rebuildingRight = false;
        }
    }

    private async Task RebuildEnhancedPlayerAsync()
    {
        if (_rightHwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(_currentVideoPath) || _closingAsync) return;

        var serial = ++_reloadSerial;
        var targetPos = _leftPlayer?.Position ?? 0;
        var videoPath = _currentVideoPath;
        var quality = BuildCurrentQuality();
        var vol = _runtime.Settings.PreviewVolume;
        var muted = _muted;

        _rebuildingRight = true;
        if (_rightBadgeText is not null)
            _rightBadgeText.Text = $"{BuildQualitySummary(quality)} · 重载中…";
        LayoutOverlayElements();

        try
        {
            var oldRight = _rightPlayer;
            _rightPlayer = null;

            // 在后台线程释放旧 libmpv，保持 UI 线程继续泵 Win32 消息，避免跨线程死锁。
            if (oldRight is not null)
                await Task.Run(oldRight.Dispose);

            if (serial != _reloadSerial || _closingAsync || _rightHwnd == IntPtr.Zero) return;

            // 重新采样当前位置与暂停态（防止卸载期间用户刚点了暂停或拖动进度）。
            var currentPos = _leftPlayer?.Position ?? targetPos;
            var currentPaused = _paused;
            var rightHwnd = _rightHwnd;
            var newRight = new MpvPreviewPlayer(
                _mpvDllPath,
                volume: vol,
                muted: muted,
                speed: 1,
                quality: quality,
                loop: true,
                logFileName: "mpv-compare-fx.log",
                startPaused: currentPaused,
                startPosition: currentPos);

            var ok = await Task.Run(() => newRight.Attach(rightHwnd) && newRight.Play(videoPath));
            if (serial != _reloadSerial || _closingAsync || !ok)
            {
                await Task.Run(newRight.Dispose);
                return;
            }

            _rightPlayer = newRight;
            _rightPlayer.SetPaused(_paused);
        }
        finally
        {
            if (serial == _reloadSerial)
            {
                _rebuildingRight = false;
                UpdateOverlayVisuals();
            }
        }
    }

    private void QualityCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressChecks) return;

        _suppressChecks = true;
        if (sender == VsrCheck && VsrCheck.IsChecked == true)
        {
            IntelVsrCheck.IsChecked = false;
            FsrCheck.IsChecked = false;
            Anime4KCheck.IsChecked = false;
            NisCheck.IsChecked = false;
        }
        else if (sender == IntelVsrCheck && IntelVsrCheck.IsChecked == true)
        {
            VsrCheck.IsChecked = false;
            FsrCheck.IsChecked = false;
            Anime4KCheck.IsChecked = false;
            RtxHdrCheck.IsChecked = false;
            NisCheck.IsChecked = false;
        }
        else if (sender == FsrCheck && FsrCheck.IsChecked == true)
        {
            VsrCheck.IsChecked = false;
            IntelVsrCheck.IsChecked = false;
            Anime4KCheck.IsChecked = false;
            NisCheck.IsChecked = false;
        }
        else if (sender == Anime4KCheck && Anime4KCheck.IsChecked == true)
        {
            VsrCheck.IsChecked = false;
            IntelVsrCheck.IsChecked = false;
            FsrCheck.IsChecked = false;
            NisCheck.IsChecked = false;
        }
        else if (sender == RtxHdrCheck && RtxHdrCheck.IsChecked == true)
        {
            IntelVsrCheck.IsChecked = false;
        }
        else if (sender == NisCheck && NisCheck.IsChecked == true)
        {
            VsrCheck.IsChecked = false;
            IntelVsrCheck.IsChecked = false;
            FsrCheck.IsChecked = false;
            Anime4KCheck.IsChecked = false;
        }
        _suppressChecks = false;

        ApplyButton.Content = "应用到设置";
        UpdateOverlayVisuals();
        _ = RebuildEnhancedPlayerAsync();
    }

    private void VideoCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VideoCombo.SelectedItem is not LocalVideoItem item) return;
        if (string.Equals(_currentVideoPath, item.FullPath, StringComparison.OrdinalIgnoreCase)) return;

        _currentVideoPath = item.FullPath;
        _ = StartBothPlayersAsync(_currentVideoPath);
    }

    private void BrowseVideoClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择用于画质对比的本地视频",
            Filter = "视频文件|*.mp4;*.mkv;*.webm;*.mov;*.avi;*.m4v|所有文件|*.*"
        };

        if (Directory.Exists(_runtime.Settings.VideoDirectory))
            dialog.InitialDirectory = _runtime.Settings.VideoDirectory;

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        var existing = _videos.FindIndex(v => string.Equals(v.FullPath, dialog.FileName, StringComparison.OrdinalIgnoreCase));
        if (existing < 0)
        {
            _videos.Insert(0, new LocalVideoItem(System.IO.Path.GetFileName(dialog.FileName), dialog.FileName));
            VideoCombo.ItemsSource = null;
            VideoCombo.ItemsSource = _videos;
            existing = 0;
        }

        VideoCombo.SelectedIndex = existing;
        _currentVideoPath = dialog.FileName;
        _ = StartBothPlayersAsync(_currentVideoPath);
    }

    private void ApplyClicked(object sender, RoutedEventArgs e)
    {
        _onApply(BuildCurrentQuality());
        ApplyButton.Content = "已应用";
    }

    private void PlayPauseClicked(object sender, RoutedEventArgs e)
    {
        if (_leftPlayer is null || _rightPlayer is null) return;

        _paused = !_paused;
        _leftPlayer.SetPaused(_paused);
        _rightPlayer.SetPaused(_paused);
        SetPlayingIcon(!_paused);
    }

    private void RewindClicked(object sender, RoutedEventArgs e)
    {
        _leftPlayer?.SeekRelative(-5);
        _rightPlayer?.SeekRelative(-5);
    }

    private void ForwardClicked(object sender, RoutedEventArgs e)
    {
        _leftPlayer?.SeekRelative(5);
        _rightPlayer?.SeekRelative(5);
    }

    private void MuteClicked(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        if (_rightPlayer is not null) _rightPlayer.Muted = _muted;
        MuteIcon.Text = _muted ? "\uE74F" : "\uE767";
    }

    private void ResetSplitClicked(object sender, RoutedEventArgs e) => SetSplit(0.5);

    private void OnSeekStart(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekEnd(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        var pos = SeekSlider.Value;
        _leftPlayer?.SeekAbsolute(pos);
        _rightPlayer?.SeekAbsolute(pos);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void MaximizeClicked(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen)
        {
            ToggleFullscreen();
            return;
        }

        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void FullscreenClicked(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _stateBeforeFullscreen = WindowState;
            _resizeBeforeFullscreen = ResizeMode;
            _topmostBeforeFullscreen = Topmost;
            _boundsBeforeFullscreen = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _isFullscreen = true;

            TitleBar.Visibility = Visibility.Collapsed;
            TitleBarRow.Height = new GridLength(0);
            ViewportBorder.Margin = new Thickness(0);
            ViewportBorder.CornerRadius = new CornerRadius(0);
            RootGrid.Margin = new Thickness(0);
            FullscreenIcon.Text = "\uE73F";

            // 用当前显示器的整屏坐标 + Normal + Topmost 直接铺满，绕开 WindowChrome 对 Maximized 的限制。
            var hwnd = new WindowInteropHelper(this).Handle;
            var monitor = MonitorFromWindow(hwnd, 0x00000002);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;

            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Left = info.Monitor.Left / dpi.DpiScaleX;
                Top = info.Monitor.Top / dpi.DpiScaleY;
                Width = (info.Monitor.Right - info.Monitor.Left) / dpi.DpiScaleX;
                Height = (info.Monitor.Bottom - info.Monitor.Top) / dpi.DpiScaleY;
            }
            else
            {
                WindowState = WindowState.Maximized;
            }

            if (_overlay is not null) _overlay.Topmost = true;
        }
        else
        {
            _isFullscreen = false;

            TitleBar.Visibility = Visibility.Visible;
            TitleBarRow.Height = new GridLength(48);
            ViewportBorder.Margin = new Thickness(16, 0, 16, 0);
            ViewportBorder.CornerRadius = new CornerRadius(10);
            FullscreenIcon.Text = "\uE740";

            if (_overlay is not null) _overlay.Topmost = false;
            Topmost = _topmostBeforeFullscreen;
            ResizeMode = _resizeBeforeFullscreen;

            if (_boundsBeforeFullscreen.Width > 0 && _boundsBeforeFullscreen.Height > 0)
            {
                Left = _boundsBeforeFullscreen.Left;
                Top = _boundsBeforeFullscreen.Top;
                Width = _boundsBeforeFullscreen.Width;
                Height = _boundsBeforeFullscreen.Height;
            }

            WindowState = _stateBeforeFullscreen;
            SyncMaximizedChrome();
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Render, SyncOverlayBounds);
    }

    private void SyncMaximizedChrome()
    {
        if (_isFullscreen) return;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Text = maximized ? "\uE923" : "\uE922";
        RootGrid.Margin = new Thickness(0);
    }

    // 处理 WM_GETMINMAXINFO：普通最大化严格限制在工作区（任务栏上方），F11 真全屏才铺满整屏。
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x0024;
        if (msg != WmGetMinMaxInfo) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, 0x00000002 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;

        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var bounds = _isFullscreen ? info.Monitor : info.Work;
        mmi.MaxPosition.X = bounds.Left - info.Monitor.Left;
        mmi.MaxPosition.Y = bounds.Top - info.Monitor.Top;
        mmi.MaxSize.X = bounds.Right - bounds.Left;
        mmi.MaxSize.Y = bounds.Bottom - bounds.Top;
        Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                e.Handled = true;
                PlayPauseClicked(this, new RoutedEventArgs());
                break;
            case Key.Left:
                e.Handled = true;
                RewindClicked(this, new RoutedEventArgs());
                break;
            case Key.Right:
                e.Handled = true;
                ForwardClicked(this, new RoutedEventArgs());
                break;
            case Key.F11:
                e.Handled = true;
                ToggleFullscreen();
                break;
            case Key.Escape:
                e.Handled = true;
                if (_isFullscreen) ToggleFullscreen();
                else Close();
                break;
        }
    }

    private void UpdateProgressAndSync()
    {
        _leftPlayer?.Pump();
        _rightPlayer?.Pump();

        if (_leftPlayer is null || _rightPlayer is null || _rebuildingRight) return;

        var leftPos = _leftPlayer.Position;
        var rightPos = _rightPlayer.Position;
        var dur = _leftPlayer.Duration;

        if (!_seeking && leftPos is double p && dur is double d && d > 0)
        {
            SeekSlider.Maximum = d;
            SeekSlider.Value = Math.Clamp(p, 0, d);
            TimeText.Text = $"{FormatTime(p)} / {FormatTime(d)}";
        }

        // 播放中如果两路出现轻微漂移（> 120ms），自动把增强路拉齐到原画时间点。
        if (!_paused && !_seeking && leftPos is double lp && rightPos is double rp && Math.Abs(lp - rp) > 0.12)
            _rightPlayer.SeekAbsolute(lp);
    }

    private void SetPlayingIcon(bool playing) => PlayPauseIcon.Text = playing ? "\uE769" : "\uE768";

    private static string FormatTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    // ── 透明跟随浮窗：分割线 + 拖动手柄 + 角标 ─────────────────────────────

    private void CreateOverlay()
    {
        if (_overlay is not null) return;

        _overlayCanvas = new Canvas { Background = Brushes.Transparent, ClipToBounds = true };

        _leftBadge = MakeBadge("原画", out _);
        _rightBadge = MakeBadge(BuildQualitySummary(BuildCurrentQuality()), out _rightBadgeText);

        _dividerLine = new Rectangle
        {
            Width = 2,
            Fill = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            IsHitTestVisible = false
        };

        _dividerHandle = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(220, 24, 24, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
            BorderThickness = new Thickness(1.5),
            Child = new TextBlock
            {
                Text = "↔",
                Foreground = Brushes.White,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            },
            IsHitTestVisible = false
        };

        _emptyHintText = new TextBlock
        {
            Text = "未找到本地视频，请先下载或点击上方「选择文件」",
            Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
            FontSize = 13,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        _overlayCanvas.Children.Add(_dividerLine);
        _overlayCanvas.Children.Add(_dividerHandle);
        _overlayCanvas.Children.Add(_leftBadge);
        _overlayCanvas.Children.Add(_rightBadge);
        _overlayCanvas.Children.Add(_emptyHintText);

        _overlay = new Window
        {
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            // 极低不透明度让整块画布可命中鼠标拖动，视觉上完全透明。
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Cursor = Cursors.SizeWE,
            Content = _overlayCanvas
        };

        _overlay.MouseLeftButtonDown += Overlay_MouseLeftButtonDown;
        _overlay.MouseMove += Overlay_MouseMove;
        _overlay.MouseLeftButtonUp += Overlay_MouseLeftButtonUp;
        _overlay.PreviewKeyDown += Window_PreviewKeyDown;

        _overlay.Show();
    }

    private static Border MakeBadge(string text, out TextBlock label)
    {
        label = new TextBlock
        {
            Text = text,
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(165, 16, 18, 24)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 4, 10, 4),
            Child = label,
            IsHitTestVisible = false
        };
    }

    private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_overlay is null || string.IsNullOrWhiteSpace(_currentVideoPath)) return;

        if (e.ClickCount == 2)
        {
            SetSplit(0.5);
            return;
        }

        _draggingSplit = true;
        _overlay.CaptureMouse();
        UpdateSplitFromMouse(e.GetPosition(_overlay));
    }

    private void Overlay_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingSplit || _overlay is null) return;
        UpdateSplitFromMouse(e.GetPosition(_overlay));
    }

    private void Overlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingSplit || _overlay is null) return;
        _draggingSplit = false;
        _overlay.ReleaseMouseCapture();
    }

    private void UpdateSplitFromMouse(Point pos)
    {
        if (_overlay is null || _overlay.ActualWidth <= 1) return;
        SetSplit(pos.X / _overlay.ActualWidth);
    }

    private void SetSplit(double ratio)
    {
        _splitRatio = Math.Clamp(ratio, 0, 1);
        CompareHost.SetSplitRatio(_splitRatio);
        LayoutOverlayElements();
    }

    private void SyncOverlayBounds()
    {
        if (_overlay is null || !IsLoaded || ViewportBorder.ActualWidth <= 0 || ViewportBorder.ActualHeight <= 0)
            return;

        try
        {
            var topLeftPx = ViewportBorder.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(this);
            _overlay.Left = topLeftPx.X / dpi.DpiScaleX;
            _overlay.Top = topLeftPx.Y / dpi.DpiScaleY;
            _overlay.Width = ViewportBorder.ActualWidth;
            _overlay.Height = ViewportBorder.ActualHeight;
            LayoutOverlayElements();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void SyncOverlayVisibility()
    {
        SyncMaximizedChrome();
        if (_overlay is null) return;
        if (WindowState == WindowState.Minimized) _overlay.Hide();
        else
        {
            _overlay.Show();
            Dispatcher.BeginInvoke(DispatcherPriority.Render, SyncOverlayBounds);
        }
    }

    private void SetEmptyHint(string? text)
    {
        if (_emptyHintText is null) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            _emptyHintText.Visibility = Visibility.Collapsed;
        }
        else
        {
            _emptyHintText.Text = text;
            _emptyHintText.Visibility = Visibility.Visible;
        }
        UpdateOverlayVisuals();
    }

    private void UpdateOverlayVisuals()
    {
        if (_rightBadgeText is not null)
            _rightBadgeText.Text = BuildQualitySummary(BuildCurrentQuality());

        var hasVideo = !string.IsNullOrWhiteSpace(_currentVideoPath) && _leftPlayer is not null;
        var vis = hasVideo ? Visibility.Visible : Visibility.Collapsed;

        if (_dividerLine is not null) _dividerLine.Visibility = vis;
        if (_dividerHandle is not null) _dividerHandle.Visibility = vis;
        if (_leftBadge is not null) _leftBadge.Visibility = vis;
        if (_rightBadge is not null) _rightBadge.Visibility = vis;

        if (_emptyHintText is not null && string.IsNullOrWhiteSpace(_currentVideoPath))
            _emptyHintText.Visibility = Visibility.Visible;

        LayoutOverlayElements();
    }

    private void LayoutOverlayElements()
    {
        if (_overlay is null || _overlayCanvas is null) return;

        var w = _overlay.Width;
        var h = _overlay.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;

        var x = Math.Clamp(w * _splitRatio, 0, w);

        if (_dividerLine is not null)
        {
            _dividerLine.Height = h;
            Canvas.SetLeft(_dividerLine, x - 1);
            Canvas.SetTop(_dividerLine, 0);
        }

        if (_dividerHandle is not null)
        {
            Canvas.SetLeft(_dividerHandle, x - _dividerHandle.Width / 2);
            Canvas.SetTop(_dividerHandle, (h - _dividerHandle.Height) / 2);
        }

        if (_leftBadge is not null)
        {
            _leftBadge.Measure(new Size(w, h));
            const double leftX = 14;
            Canvas.SetLeft(_leftBadge, leftX);
            Canvas.SetTop(_leftBadge, 14);
            var bw = _leftBadge.DesiredSize.Width;
            var bh = _leftBadge.DesiredSize.Height;
            var visibleWidth = Math.Clamp(x - leftX, 0, bw);
            _leftBadge.Clip = new RectangleGeometry(new Rect(0, 0, visibleWidth, bh));
        }

        if (_rightBadge is not null)
        {
            _rightBadge.Measure(new Size(w, h));
            var bw = _rightBadge.DesiredSize.Width;
            var bh = _rightBadge.DesiredSize.Height;
            var rightX = Math.Max(14, w - bw - 14);
            Canvas.SetLeft(_rightBadge, rightX);
            Canvas.SetTop(_rightBadge, 14);
            var clipLeft = Math.Clamp(x - rightX, 0, bw);
            _rightBadge.Clip = new RectangleGeometry(new Rect(clipLeft, 0, Math.Max(0, bw - clipLeft), bh));
        }

        if (_emptyHintText is not null && _emptyHintText.Visibility == Visibility.Visible)
        {
            _emptyHintText.Measure(new Size(w, h));
            Canvas.SetLeft(_emptyHintText, Math.Max(0, (w - _emptyHintText.DesiredSize.Width) / 2));
            Canvas.SetTop(_emptyHintText, Math.Max(0, (h - _emptyHintText.DesiredSize.Height) / 2));
        }
    }

    private void DisposePlayers()
    {
        _leftPlayer?.Dispose();
        _leftPlayer = null;
        _rightPlayer?.Dispose();
        _rightPlayer = null;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _timer.Stop();
        if (_overlay is not null)
        {
            var overlay = _overlay;
            _overlay = null;
            overlay.Close();
        }

        // 先隐藏窗口并在后台把两路 libmpv 彻底释放，等释放完再真正关闭销毁 HWND，
        // 避免 HWND 先被 DestroyWindowCore 毁掉导致 libmpv 卸载卡死或下次打开死锁。
        if (!_closingAsync && (_leftPlayer is not null || _rightPlayer is not null))
        {
            e.Cancel = true;
            _closingAsync = true;
            _reloadSerial++;
            Hide();

            var left = _leftPlayer;
            var right = _rightPlayer;
            _leftPlayer = null;
            _rightPlayer = null;

            _pendingCleanup = Task.Run(() =>
            {
                left?.Stop();
                right?.Stop();
                left?.Dispose();
                right?.Dispose();
            });

            _ = FinishCloseAfterCleanupAsync();
            return;
        }

        base.OnClosing(e);
    }

    private async Task FinishCloseAfterCleanupAsync()
    {
        try
        {
            await _pendingCleanup;
        }
        finally
        {
            await Dispatcher.InvokeAsync(Close);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
