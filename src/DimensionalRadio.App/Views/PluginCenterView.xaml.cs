using System;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DimensionalRadio.App.Views;

public partial class PluginCenterView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

    public PluginCenterView()
    {
        InitializeComponent();
        _ = new ListWaterfallReveal(PluginList);
    }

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
