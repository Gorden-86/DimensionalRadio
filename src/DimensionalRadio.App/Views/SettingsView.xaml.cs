using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class SettingsView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private SettingsViewModel? _boundVm;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += (_, _) => Unhook();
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
            case nameof(SettingsViewModel.ShowAppearanceTab) when _boundVm.ShowAppearanceTab:
                FadeSlideUp(AppearanceTabRoot, AppearanceTabSlide);
                break;
            case nameof(SettingsViewModel.ShowPluginsTab) when _boundVm.ShowPluginsTab:
                FadeSlideUp(PluginsTabRoot, PluginsTabSlide);
                SlideInFromRight(PluginDetailCard, PluginDetailSlide);
                break;
            case nameof(SettingsViewModel.ShowHotkeysTab) when _boundVm.ShowHotkeysTab:
                FadeSlideUp(HotkeysTabRoot, HotkeysTabSlide);
                break;
            case nameof(SettingsViewModel.ShowStorageTab) when _boundVm.ShowStorageTab:
                FadeSlideUp(StorageTabRoot, StorageTabSlide);
                AnimateStorageRing();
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
}
