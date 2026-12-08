using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.Views;

public partial class SettingsView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly string[] StorageTips =
    [
        "视频源下载 720P 并开启视频超分（RTX / Intel VSR）或 NIS 锐化，配合画面去色带，体积减半同时保持清晰观感。",
        "在「插件中心」或「外观」清理长期不用的插件与样式包，释放本地空间。",
        "开启右侧自动清理策略，3 天未使用的未绑定缓存视频会在启动时自动释放。",
        "分享场景给同好时优先使用 DR1 口令，无需附带大体积本地视频文件。"
    ];

    private readonly DispatcherTimer _tipTimer;
    private int _tipIndex;
    private SettingsViewModel? _boundVm;

    private bool _isDraggingToastPill;
    private Point _toastDragOffset;
    private TrackToastPosition _toastPosBeforeDrag;

    public SettingsView()
    {
        InitializeComponent();
        _tipTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _tipTimer.Tick += (_, _) => AdvanceStorageTip(animate: true);
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        PreviewKeyDown += OnViewPreviewKeyDown;
        Unloaded += (_, _) =>
        {
            _tipTimer.Stop();
            Unhook();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_boundVm is null && DataContext is SettingsViewModel vm)
        {
            _boundVm = vm;
            _boundVm.PropertyChanged += OnVmPropertyChanged;
        }

        // 点开设置页自动静默检查更新，有新版本时点亮「关于」与版本号旁的小红点。
        if (_boundVm is not null) _ = _boundVm.CheckUpdateSilentlyOnEnterAsync();

        ApplyStorageTip(_tipIndex, animate: false);
        SyncStorageTipTimer();
        PositionToastPreviewPill(animate: false);

        // 从插件中心或正在播放页跳过来时，FocusPlugin 发生在视图加载之前，这里补上整页上浮与右侧滑入动画。
        if (_boundVm is { ShowPluginsTab: true })
        {
            FadeSlideUp(PluginsTabRoot, PluginsTabSlide);
            SlideInFromRight(PluginDetailCard, PluginDetailSlide);
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundVm = e.NewValue as SettingsViewModel;
        if (_boundVm is not null) _boundVm.PropertyChanged += OnVmPropertyChanged;
    }

    private void Unhook()
    {
        if (_boundVm is null) return;
        _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null) return;

        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.SelectedPluginGroup) when _boundVm.ShowPluginsTab:
                SlideInFromRight(PluginDetailCard, PluginDetailSlide);
                break;
            case nameof(SettingsViewModel.ShowGeneralTab) when _boundVm.ShowGeneralTab:
                FadeSlideUp(GeneralTabRoot, GeneralTabSlide);
                break;
            case nameof(SettingsViewModel.ShowWallpaperTab) when _boundVm.ShowWallpaperTab:
                FadeSlideUp(WallpaperTabRoot, WallpaperTabSlide);
                break;
            case nameof(SettingsViewModel.ShowAppearanceTab) when _boundVm.ShowAppearanceTab:
                FadeSlideUp(AppearanceTabRoot, AppearanceTabSlide);
                break;
            case nameof(SettingsViewModel.ShowNotificationTab) when _boundVm.ShowNotificationTab:
                FadeSlideUp(NotificationTabRoot, NotificationTabSlide);
                PositionToastPreviewPill(animate: false);
                break;
            case nameof(SettingsViewModel.TrackToastPosition):
                if (!_isDraggingToastPill) PositionToastPreviewPill(animate: true);
                break;
            case nameof(SettingsViewModel.ShowPluginsTab) when _boundVm.ShowPluginsTab:
                FadeSlideUp(PluginsTabRoot, PluginsTabSlide);
                SlideInFromRight(PluginDetailCard, PluginDetailSlide);
                break;
            case nameof(SettingsViewModel.ShowHotkeysTab) when _boundVm.ShowHotkeysTab:
                FadeSlideUp(HotkeysTabRoot, HotkeysTabSlide);
                break;
            case nameof(SettingsViewModel.ShowStorageTab):
                SyncStorageTipTimer();
                if (_boundVm.ShowStorageTab)
                {
                    FadeSlideUp(StorageTabRoot, StorageTabSlide);
                    AnimateStorageRing();
                }
                break;
            case nameof(SettingsViewModel.StorageRingSegments) when _boundVm.ShowStorageTab:
                AnimateStorageRing();
                break;
            case nameof(SettingsViewModel.ShowAboutTab) when _boundVm.ShowAboutTab:
                FadeSlideUp(AboutTabRoot, AboutTabSlide);
                break;
            case nameof(SettingsViewModel.HasSearchQuery) when _boundVm.HasSearchQuery:
                FadeSlideUp(SearchOverlayRoot, SearchOverlaySlide);
                break;
        }
    }

    /// <summary>搜索结果行瀑布式错峰淡入上滑，每次刷新关键词都丝滑铺开。</summary>
    private void OnSearchItemLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement item) return;

        var idx = ItemsControl.GetAlternationIndex(item);
        if (idx < 0) idx = 0;
        var delay = TimeSpan.FromMilliseconds(Math.Min(idx, 12) * 22);
        var duration = TimeSpan.FromMilliseconds(190);

        var translate = new TranslateTransform(0, 10);
        item.RenderTransform = translate;
        item.Opacity = 0;

        item.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration)
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, duration)
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        });
    }

    /// <summary>切换左侧插件时，右侧详情卡片从右侧轻快滑入。</summary>
    private void SlideInFromRight(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        target.Opacity = 0;
        transform.X = 28;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(250);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(28, 0, duration) { EasingFunction = EaseOut });
        });
    }

    /// <summary>切换顶部设置分区时，等目标区域从 Collapsed 展开布局完成后再淡入上浮。</summary>
    private void FadeSlideUp(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        target.Opacity = 0;
        transform.Y = 14;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(250);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = EaseOut });
        });
    }

    /// <summary>空间大圆环入场：轻微缩放加顺时针柔和旋入。</summary>
    private void AnimateStorageRing()
    {
        var duration = TimeSpan.FromMilliseconds(520);
        StorageRingHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut });
        StorageRingScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.88, 1.0, duration) { EasingFunction = EaseOut });
        StorageRingScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.88, 1.0, duration) { EasingFunction = EaseOut });
        StorageRingRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-36, 0, duration) { EasingFunction = EaseOut });
    }

    /// <summary>每段圆环弧线加载时按自身弧长顺时针描边展开。</summary>
    private void OnRingSegmentLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Path { DataContext: StorageRingSegment segment } path) return;

        var anim = new DoubleAnimation(segment.DashLength, 0, TimeSpan.FromMilliseconds(640))
        {
            BeginTime = segment.Delay,
            EasingFunction = EaseOut
        };
        path.BeginAnimation(Shape.StrokeDashOffsetProperty, anim);
    }

    /// <summary>关于页的开发者名字，连点五次进开发者选项。</summary>
    private void OnDeveloperTap(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is SettingsViewModel settings) settings.TapDeveloper();
    }

    private void OnHotkeyRecordClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HotkeyItemVm item } button || _boundVm is null) return;

        foreach (var entry in _boundVm.HotkeyItems)
            entry.IsRecording = ReferenceEquals(entry, item);

        button.Focus();
    }

    private void OnHotkeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Button { DataContext: HotkeyItemVm item } || !item.IsRecording || _boundVm is null) return;

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            item.IsRecording = false;
            return;
        }

        var gesture = GlobalHotkeyManager.FormatGesture(Keyboard.Modifiers, key);
        if (gesture is null) return;

        _boundVm.UpdateHotkey(item, gesture);
    }

    private void OnHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Button { DataContext: HotkeyItemVm item } && item.IsRecording)
            item.IsRecording = false;
    }

    /// <summary>
    /// 插件的颜色设置项：点色块弹调色板，选好把 hex 写回设置项。
    /// 值走 Text 属性，和普通文本项共用同一条保存链。
    /// </summary>
    private void OnPickPluginColor(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginSettingVm item }) return;
        if (Window.GetWindow(this) is not { } owner) return;

        var picker = new ColorPickerWindow(item.Text) { Owner = owner };
        if (picker.ShowDialog() == true) item.Text = picker.SelectedHex;
    }

    private void OnAddPluginFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginSettingVm item }) return;

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"选择{item.Label}"
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            item.AddFolder(dialog.FolderName);
    }

    private void OnRemovePluginFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string folder } button) return;

        DependencyObject? current = button;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: PluginSettingVm item })
            {
                item.RemoveFolder(folder);
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    private void OnStorageTipClicked(object sender, MouseButtonEventArgs e)
    {
        AdvanceStorageTip(animate: true);
        if (_tipTimer.IsEnabled)
        {
            _tipTimer.Stop();
            _tipTimer.Start();
        }
    }

    private void SyncStorageTipTimer()
    {
        if (IsLoaded && _boundVm is { ShowStorageTab: true })
            _tipTimer.Start();
        else
            _tipTimer.Stop();
    }

    private void AdvanceStorageTip(bool animate)
    {
        _tipIndex = (_tipIndex + 1) % StorageTips.Length;
        ApplyStorageTip(_tipIndex, animate);
    }

    private void ApplyStorageTip(int index, bool animate)
    {
        if (StorageTipText is null || StorageTipSlide is null) return;

        StorageTipText.Text = StorageTips[index];

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.CornflowerBlue;
        var border = TryFindResource("BorderBrush") as Brush ?? Brushes.Gray;
        Border[] dots = [TipDot0, TipDot1, TipDot2, TipDot3];
        for (var i = 0; i < dots.Length; i++)
        {
            dots[i].Width = i == index ? 14 : 5;
            dots[i].Background = i == index ? accent : border;
        }

        if (!animate) return;

        var duration = TimeSpan.FromMilliseconds(220);
        StorageTipText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
        StorageTipSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, duration) { EasingFunction = EaseOut });
    }

    private static (double X, double Y) GetToastPillAnchor(TrackToastPosition position) => position switch
    {
        TrackToastPosition.TopLeft => (12, 12),
        TrackToastPosition.TopCenter => (140, 12),
        TrackToastPosition.TopRight => (268, 12),
        TrackToastPosition.BottomLeft => (12, 162),
        TrackToastPosition.BottomCenter => (140, 162),
        TrackToastPosition.BottomRight => (268, 162),
        _ => (140, 12)
    };

    private static readonly TrackToastPosition[] AllToastPositions =
    [
        TrackToastPosition.TopLeft,
        TrackToastPosition.TopCenter,
        TrackToastPosition.TopRight,
        TrackToastPosition.BottomLeft,
        TrackToastPosition.BottomCenter,
        TrackToastPosition.BottomRight
    ];

    private void PositionToastPreviewPill(bool animate)
    {
        if (_boundVm is null || ToastPreviewSlide is null) return;
        var (x, y) = GetToastPillAnchor(_boundVm.TrackToastPosition);

        if (!animate)
        {
            ToastPreviewSlide.BeginAnimation(TranslateTransform.XProperty, null);
            ToastPreviewSlide.BeginAnimation(TranslateTransform.YProperty, null);
            ToastPreviewSlide.X = x;
            ToastPreviewSlide.Y = y;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(220);
        ToastPreviewSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, duration) { EasingFunction = EaseOut });
        ToastPreviewSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, duration) { EasingFunction = EaseOut });
    }

    private void OnToastPillMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_boundVm is null) return;

        ToastPreviewSlide.BeginAnimation(TranslateTransform.XProperty, null);
        ToastPreviewSlide.BeginAnimation(TranslateTransform.YProperty, null);

        var pos = e.GetPosition(ToastScreenCanvas);
        _toastDragOffset = new Point(pos.X - ToastPreviewSlide.X, pos.Y - ToastPreviewSlide.Y);
        _toastPosBeforeDrag = _boundVm.TrackToastPosition;
        _isDraggingToastPill = true;
        ToastPreviewPill.CaptureMouse();
        e.Handled = true;
    }

    private void OnToastPillMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingToastPill || _boundVm is null) return;

        var pos = e.GetPosition(ToastScreenCanvas);
        var maxX = ToastScreenCanvas.Width - ToastPreviewPill.Width;
        var maxY = ToastScreenCanvas.Height - ToastPreviewPill.Height;
        var x = Math.Clamp(pos.X - _toastDragOffset.X, 4, maxX - 4);
        var y = Math.Clamp(pos.Y - _toastDragOffset.Y, 4, maxY - 4);

        // 靠近任意定位点时自动吸附。
        var nearest = FindNearestToastPosition(x, y, out var dist);
        if (dist <= 36)
        {
            var anchor = GetToastPillAnchor(nearest);
            ToastPreviewSlide.X = anchor.X;
            ToastPreviewSlide.Y = anchor.Y;
            if (_boundVm.TrackToastPosition != nearest) _boundVm.TrackToastPosition = nearest;
        }
        else
        {
            ToastPreviewSlide.X = x;
            ToastPreviewSlide.Y = y;
        }
    }

    private void OnToastPillMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingToastPill) return;
        FinishToastPillDrag(cancel: false);
        e.Handled = true;
    }

    private void OnToastPillLostCapture(object sender, MouseEventArgs e)
    {
        if (!_isDraggingToastPill) return;
        FinishToastPillDrag(cancel: false);
    }

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isDraggingToastPill)
        {
            FinishToastPillDrag(cancel: true);
            e.Handled = true;
        }
    }

    private void FinishToastPillDrag(bool cancel)
    {
        _isDraggingToastPill = false;
        if (ToastPreviewPill.IsMouseCaptured) ToastPreviewPill.ReleaseMouseCapture();
        if (_boundVm is null) return;

        if (cancel)
        {
            _boundVm.TrackToastPosition = _toastPosBeforeDrag;
        }
        else
        {
            var nearest = FindNearestToastPosition(ToastPreviewSlide.X, ToastPreviewSlide.Y, out _);
            _boundVm.TrackToastPosition = nearest;
        }

        PositionToastPreviewPill(animate: true);
    }

    private static TrackToastPosition FindNearestToastPosition(double x, double y, out double bestDist)
    {
        var best = TrackToastPosition.TopCenter;
        bestDist = double.MaxValue;
        foreach (var candidate in AllToastPositions)
        {
            var (ax, ay) = GetToastPillAnchor(candidate);
            var d = double.Hypot(x - ax, y - ay);
            if (d < bestDist)
            {
                bestDist = d;
                best = candidate;
            }
        }
        return best;
    }
}
