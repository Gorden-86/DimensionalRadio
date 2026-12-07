using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App;

/// <summary>
/// 主窗口。标题栏是自绘的，系统的非客户区只在拖动、缩放和吸附时起作用。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static string? _lastHandledShareCode;
    private bool _allowClose;
    private bool _isPromptingShareCode;
    private MainViewModel? _boundVm;
    private int _pageAnimVersion;

    /// <summary>记录程序自己刚复制出去的 DR1 口令，切回主窗口时不重复弹出导入窗。</summary>
    public static void MarkSelfCopiedShareCode(string code)
    {
        if (!string.IsNullOrWhiteSpace(code)) _lastHandledShareCode = code.Trim();
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null) _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        _boundVm = e.NewValue as MainViewModel;
        if (_boundVm is not null) _boundVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.CurrentPage)) return;

        // 先把新页压到起始态，等 DataTemplate 构建、Refresh 与首轮布局完成后再起跑动画，
        // 避免场景库、插件中心、设置等较重页面在布局耗时里把动画时钟吃掉。
        var version = ++_pageAnimVersion;
        PageHost.BeginAnimation(OpacityProperty, null);
        PageSlide.BeginAnimation(TranslateTransform.YProperty, null);
        PageHost.Opacity = 0;
        PageSlide.Y = 14;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (version != _pageAnimVersion) return;

            var duration = TimeSpan.FromMilliseconds(260);
            PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            PageSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = EaseOut });
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        WindowAppearance.Apply(this, !App.IsLightTheme);

        // 任务栏缩略图要窗口句柄，挂在这里之后开关和封面就能往里推了。
        TaskbarThumbnail.Attach(new WindowInteropHelper(this).Handle);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        WindowAppearance.Apply(this);
    }

    /// <summary>
    /// 仅在主窗口切回前台时检查一次剪贴板：识别到新的有效 DR1 口令即弹出导入预览，
    /// 不挂全局常驻监听，同一条口令或程序自己刚复制的口令不重复打扰。
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        TryPromptClipboardShareCode();
    }

    private void TryPromptClipboardShareCode()
    {
        if (!IsLoaded || _isPromptingShareCode || OwnedWindows.Count > 0 || _boundVm is null) return;

        string clip;
        try
        {
            if (!Clipboard.ContainsText()) return;
            clip = Clipboard.GetText();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(clip) || !clip.Contains(WorkPackService.ShareCodePrefix, StringComparison.Ordinal))
            return;

        var key = clip.Trim();
        if (string.Equals(key, _lastHandledShareCode, StringComparison.Ordinal)) return;

        if (!WorkPackService.TryParseShareCode(key, out _, out _)) return;

        _lastHandledShareCode = key;
        _isPromptingShareCode = true;

        var library = _boundVm.Library;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            try
            {
                await library.OpenDetectedShareCodeAsync(key);
            }
            finally
            {
                _isPromptingShareCode = false;
            }
        });
    }

    /// <summary>
    /// 点右上角叉不等于退出。先把三条路问清楚，免得用户以为关了、
    /// 结果壁纸还在放，任务栏里也没有窗口。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            DetachViewModel();
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;

        // 不能在 Closing 里再同步关一次窗，WPF 会当成关闭期间的操作抛异常。
        Dispatcher.BeginInvoke(new Action(AskExit));
    }

    private void AskExit()
    {
        switch (ExitConfirmWindow.Ask(this))
        {
            case ExitChoice.Exit:
                _allowClose = true;
                Close();
                break;

            case ExitChoice.Tray:
                HideToTray();
                break;
        }
    }

    /// <summary>窗口真要关了，先把界面和运行时的连接断掉，免得往已经关掉的窗口上推状态。</summary>
    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }
        if (DataContext is MainViewModel viewModel) viewModel.Detach();
    }

    public void HideToTray()
    {
        Hide();
        WindowState = WindowState.Minimized;
        App.Tray?.NotifyHidden();
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>真的退出。托盘菜单也走这里，不弹二次确认。</summary>
    public void Exit()
    {
        _allowClose = true;
        Close();
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    /// <summary>样式包带来的背景图。传 null 就撤掉，回到纯色背景。</summary>
    public void ApplyBackdrop(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            Backdrop.Visibility = Visibility.Collapsed;
            BackdropScrim.Visibility = Visibility.Collapsed;
            BackdropBrush.ImageSource = null;
            return;
        }

        try
        {
            BackdropBrush.ImageSource = new BitmapImage(new Uri(imagePath));
            Backdrop.Visibility = Visibility.Visible;
            BackdropScrim.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"背景图加载失败：{imagePath}", exception);
            Backdrop.Visibility = Visibility.Collapsed;
            BackdropScrim.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>换主题时把标题栏也刷过来，不然窗口顶上一块黑。</summary>
    public void ApplyTitleBarTheme(bool dark) => WindowAppearance.Apply(this, dark);

    // ============ 拖拽本地视频/图片/网页直接给当前歌曲配壁纸 ============

    private CancellationTokenSource? _toastCts;

    private void OnWindowDragEnter(object sender, DragEventArgs e)
    {
        var file = ExtractWallpaperFile(e.Data);
        if (file is null) return;

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        DropFileText.Text = Path.GetFileName(file);
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        var file = ExtractWallpaperFile(e.Data);
        if (file is null)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var file = ExtractWallpaperFile(e.Data);
        if (file is null) return;

        e.Handled = true;
        var runtime = App.Runtime;
        if (runtime is null || runtime.State.TrackId is null)
        {
            ShowDropToast("先播放一首歌，再拖入壁纸文件");
            return;
        }

        var type = ResolveWallpaperType(file);
        if (type == SceneResourceType.Video && !MpvLibrary.IsAvailable())
        {
            ShowDropToast("视频壁纸需要 libmpv，请先在插件中心安装");
            return;
        }

        try
        {
            var workName = await runtime.AssignWallpaperToCurrentTrackAsync(file, type);
            ShowDropToast($"已将「{Path.GetFileName(file)}」设为「{workName}」壁纸");
        }
        catch (Exception ex)
        {
            ShowDropToast(ex.Message);
        }
    }

    private static string? ExtractWallpaperFile(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop)) return null;
        if (data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return null;

        var first = files[0];
        if (!File.Exists(first)) return null;

        var ext = Path.GetExtension(first).ToLowerInvariant();
        return ext is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi"
            or ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif"
            or ".html" or ".htm"
            ? first
            : null;
    }

    private static SceneResourceType ResolveWallpaperType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => SceneResourceType.Web,
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" => SceneResourceType.Image,
            _ => SceneResourceType.Video
        };

    /// <summary>右下角弹出轻量反馈气泡，2.8 秒后自动淡出收回。</summary>
    public void ShowToast(string message) => ShowDropToast(message);

    private async void ShowDropToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        DropToastText.Text = message;
        DropToast.Visibility = Visibility.Visible;
        DropToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
        DropToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });

        try
        {
            await Task.Delay(2800, token);
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut };
            fadeOut.Completed += (_, _) =>
            {
                if (!token.IsCancellationRequested) DropToast.Visibility = Visibility.Collapsed;
            };
            DropToast.BeginAnimation(OpacityProperty, fadeOut);
            DropToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
        }
        catch (OperationCanceledException)
        {
        }
    }
}
