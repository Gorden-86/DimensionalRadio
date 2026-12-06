using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class LibraryView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private LibraryViewModel? _boundVm;

    public LibraryView()
    {
        InitializeComponent();
        _ = new ListWaterfallReveal(WorkList);
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => Unhook();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundVm = e.NewValue as LibraryViewModel;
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
            case nameof(LibraryViewModel.SelectedWork) when _boundVm.SelectedWork is not null:
                SlideInFromRight(WorkDetailRoot, WorkDetailSlide);
                break;
            case nameof(LibraryViewModel.ShowScenesTab) when _boundVm.ShowScenesTab:
                FadeSlideUp(ScenesTabRoot, ScenesTabSlide);
                break;
            case nameof(LibraryViewModel.ShowWorkTab) when _boundVm.ShowWorkTab:
                FadeSlideUp(WorkTabRoot, WorkTabSlide);
                break;
        }
    }

    private void SlideInFromRight(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        target.Opacity = 0;
        transform.X = 28;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(28, 0, duration) { EasingFunction = EaseOut });
        });
    }

    private void FadeSlideUp(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        target.Opacity = 0;
        transform.Y = 14;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = EaseOut });
        });
    }
}
