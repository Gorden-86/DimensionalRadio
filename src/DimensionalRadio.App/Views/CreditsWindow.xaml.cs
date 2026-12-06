using System.Windows;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

/// <summary>致谢与版权弹窗：展示主程序版权、全部已加载插件作者与版权署名，以及本地缓存的赞助者名单。</summary>
public partial class CreditsWindow : Window
{
    public CreditsWindow(IReadOnlyList<PluginHost.PluginCreditEntry> pluginCredits)
    {
        InitializeComponent();

        if (pluginCredits.Count > 0)
            PluginList.ItemsSource = pluginCredits;
        else
            PluginsSection.Visibility = Visibility.Collapsed;

        var sponsors = SponsorsStore.LoadLocal();
        if (sponsors.Count > 0)
        {
            SponsorList.ItemsSource = sponsors;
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
