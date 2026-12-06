using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class PluginCenterView : UserControl
{
    private const double RejectedDetailsMaxHeight = 132;
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };

    private readonly Dictionary<FrameworkElement, int> _revealVersions = new();
    private PluginCenterViewModel? _vm;

    public PluginCenterView()
    {
        InitializeComponent();
        _ = new ListWaterfallReveal(PluginList);
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();
        AttachViewModel(e.NewValue as PluginCenterViewModel);
        if (IsLoaded) SyncBanners(animate: true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as PluginCenterViewModel);
        if (_vm is null) return;

        // 首次进页时先保持横幅折叠，等首帧布局就绪后轻柔展开，避免闪一下再重播。
        SetBannerState(HighlightBanner, HighlightSlide, false, double.PositiveInfinity, -6, animate: false);
        SetBannerState(RejectedBanner, RejectedSlide, false, double.PositiveInfinity, 8, animate: false);
        SetBannerState(RejectedDetails, RejectedDetailsSlide, _vm.RejectedExpanded, RejectedDetailsMaxHeight, -4, animate: false);
        SetBannerState(DeveloperBanner, DeveloperSlide, false, double.PositiveInfinity, 8, animate: false);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_vm is null || !IsLoaded) return;
            if (_vm.ShowHighlightBanner) AnimateBanner(HighlightBanner, HighlightSlide, true, double.PositiveInfinity, -6);
            if (_vm.ShowRejectedBanner) AnimateBanner(RejectedBanner, RejectedSlide, true, double.PositiveInfinity, 8);
            if (_vm.DeveloperMode) AnimateBanner(DeveloperBanner, DeveloperSlide, true, double.PositiveInfinity, 8);
        });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachViewModel();

    private void AttachViewModel(PluginCenterViewModel? vm)
    {
        if (vm is null || ReferenceEquals(_vm, vm)) return;
        _vm = vm;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void DetachViewModel()
    {
        if (_vm is null) return;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = null;
    }

    private void SyncBanners(bool animate)
    {
        if (_vm is null) return;

        SetBannerState(HighlightBanner, HighlightSlide, _vm.ShowHighlightBanner, double.PositiveInfinity, -6, animate);
        SetBannerState(RejectedBanner, RejectedSlide, _vm.ShowRejectedBanner, double.PositiveInfinity, 8, animate);
        SetBannerState(RejectedDetails, RejectedDetailsSlide, _vm.RejectedExpanded, RejectedDetailsMaxHeight, -4, animate);
        SetBannerState(DeveloperBanner, DeveloperSlide, _vm.DeveloperMode, double.PositiveInfinity, 8, animate);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        switch (e.PropertyName)
        {
            case nameof(PluginCenterViewModel.ShowHighlightBanner):
                SetBannerState(HighlightBanner, HighlightSlide, _vm.ShowHighlightBanner, double.PositiveInfinity, -6, animate: true);
                break;

            case nameof(PluginCenterViewModel.ShowRejectedBanner):
                SetBannerState(RejectedBanner, RejectedSlide, _vm.ShowRejectedBanner, double.PositiveInfinity, 8, animate: true);
                break;

            case nameof(PluginCenterViewModel.RejectedExpanded):
                SetBannerState(RejectedDetails, RejectedDetailsSlide, _vm.RejectedExpanded, RejectedDetailsMaxHeight, -4, animate: true);
                break;

            case nameof(PluginCenterViewModel.DeveloperMode):
                SetBannerState(DeveloperBanner, DeveloperSlide, _vm.DeveloperMode, double.PositiveInfinity, 8, animate: true);
                break;
        }
    }

    private void SetBannerState(
        FrameworkElement element,
        TranslateTransform slide,
        bool visible,
        double naturalMaxHeight,
        double slideOffsetY,
        bool animate)
    {
        if (!animate)
        {
            NextVersion(element);
            element.BeginAnimation(MaxHeightProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            element.MaxHeight = naturalMaxHeight;
            element.Opacity = visible ? 1 : 0;
            slide.Y = 0;
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        AnimateBanner(element, slide, visible, naturalMaxHeight, slideOffsetY);
    }

    /// <summary>
    /// 统一手风琴 + 淡入淡出 + 轻位移过渡：通过 MaxHeight 裁切展开/收起，文字与边框零压扁变形。
    /// </summary>
    private void AnimateBanner(
        FrameworkElement element,
        TranslateTransform slide,
        bool show,
        double naturalMaxHeight,
        double slideOffsetY)
    {
        var version = NextVersion(element);

        if (show)
        {
            element.BeginAnimation(MaxHeightProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);

            element.Visibility = Visibility.Visible;
            element.MaxHeight = naturalMaxHeight;

            var measureWidth = ResolveMeasureWidth(element);
            var measureCap = double.IsInfinity(naturalMaxHeight) ? 1200 : naturalMaxHeight;
            element.Measure(new Size(measureWidth, measureCap));
            var targetHeight = Math.Min(element.DesiredSize.Height, measureCap);
            if (targetHeight < 1) targetHeight = 44;

            element.MaxHeight = 0;
            element.Opacity = 0;
            slide.Y = slideOffsetY;

            var duration = TimeSpan.FromMilliseconds(240);
            var heightAnim = new DoubleAnimation(0, targetHeight, duration) { EasingFunction = EaseOut };
            heightAnim.Completed += (_, _) =>
            {
                if (!IsCurrentVersion(element, version)) return;
                element.BeginAnimation(MaxHeightProperty, null);
                element.MaxHeight = naturalMaxHeight;
            };

            element.BeginAnimation(MaxHeightProperty, heightAnim);
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = EaseOut });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slideOffsetY, 0, duration) { EasingFunction = EaseOut });
        }
        else
        {
            if (element.Visibility != Visibility.Visible) return;

            var currentHeight = element.ActualHeight > 0 ? element.ActualHeight : element.DesiredSize.Height;
            if (currentHeight < 1)
            {
                element.Visibility = Visibility.Collapsed;
                return;
            }

            element.BeginAnimation(MaxHeightProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);

            element.MaxHeight = currentHeight;

            var duration = TimeSpan.FromMilliseconds(190);
            var heightAnim = new DoubleAnimation(currentHeight, 0, duration) { EasingFunction = EaseInOut };
            heightAnim.Completed += (_, _) =>
            {
                if (!IsCurrentVersion(element, version)) return;
                element.BeginAnimation(MaxHeightProperty, null);
                element.BeginAnimation(OpacityProperty, null);
                slide.BeginAnimation(TranslateTransform.YProperty, null);
                element.Visibility = Visibility.Collapsed;
                element.MaxHeight = naturalMaxHeight;
                element.Opacity = 1;
                slide.Y = 0;
            };

            element.BeginAnimation(MaxHeightProperty, heightAnim);
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(element.Opacity, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseOut });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slide.Y, slideOffsetY, duration) { EasingFunction = EaseInOut });
        }
    }

    private double ResolveMeasureWidth(FrameworkElement element)
    {
        if (element.ActualWidth > 0) return element.ActualWidth;
        if (element.Parent is FrameworkElement parent && parent.ActualWidth > 0)
        {
            return Math.Max(120, parent.ActualWidth - element.Margin.Left - element.Margin.Right);
        }

        return Math.Max(200, ActualWidth > 0 ? ActualWidth - 64 : 720);
    }

    private int NextVersion(FrameworkElement element)
    {
        var next = _revealVersions.TryGetValue(element, out var current) ? current + 1 : 1;
        _revealVersions[element] = next;
        return next;
    }

    private bool IsCurrentVersion(FrameworkElement element, int version) =>
        _revealVersions.TryGetValue(element, out var current) && current == version;

    /// <summary>切换左侧选中的插件时，右侧详情卡做 240ms 轻柔淡入 + 上浮过渡。</summary>
    private void OnPluginSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DetailCard is null || DetailSlide is null) return;

        DetailCard.BeginAnimation(OpacityProperty, null);
        DetailSlide.BeginAnimation(TranslateTransform.YProperty, null);
        DetailCard.Opacity = 0.2;
        DetailSlide.Y = 12;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            DetailCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, duration) { EasingFunction = EaseOut });
            DetailSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, duration) { EasingFunction = EaseOut });
        });
    }
}
