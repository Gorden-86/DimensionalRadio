using System.Windows;

namespace DimensionalRadio.App.Views;

/// <summary>致谢与版权弹窗：展示主程序版权、全部已加载插件作者与版权署名，以及后续赞助者名单。</summary>
public partial class CreditsWindow : Window
{
    /// <summary>赞助与特别鸣谢名单。后续有赞助者时直接往这里加名字即可自动展示。</summary>
    private static readonly string[] Sponsors = [];

    public CreditsWindow(IReadOnlyList<PluginHost.PluginCreditEntry> pluginCredits)
    {
        InitializeComponent();

        if (pluginCredits.Count > 0)
            PluginList.ItemsSource = pluginCredits;
        else
            PluginsSection.Visibility = Visibility.Collapsed;

        if (Sponsors.Length > 0)
        {
            SponsorList.ItemsSource = Sponsors;
            SponsorsSection.Visibility = Visibility.Visible;
        }
    }

    private void OpenHomepageClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && !string.IsNullOrWhiteSpace(url))
            Shell.OpenUrl(url);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
