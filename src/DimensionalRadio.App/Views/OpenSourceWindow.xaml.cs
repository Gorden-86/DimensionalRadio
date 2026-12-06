using System.Windows;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.App;

namespace DimensionalRadio.App.Views;

/// <summary>开源许可列表。上半是本程序自己的依赖，下半按插件分组列插件带进来的库，每一项都能跳到项目主页。</summary>
public partial class OpenSourceWindow : Window
{
    public OpenSourceWindow(IReadOnlyList<PluginOssGroup> pluginGroups)
    {
        InitializeComponent();
        Entries.ItemsSource = OpenSourceCatalog.All;

        // 主程序已经声明过的库不在插件分组里重复刷屏；去重后无独有库的分组整组不显示。
        var hostNames = OpenSourceCatalog.All
            .Select(entry => entry.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var filtered = pluginGroups
            .Select(group => group with
            {
                Entries = group.Entries
                    .Where(entry => !hostNames.Contains(entry.Name))
                    .ToArray()
            })
            .Where(group => group.Entries.Count > 0)
            .ToArray();

        PluginGroups.ItemsSource = filtered;
        if (filtered.Length > 0) PluginSection.Visibility = Visibility.Visible;
    }

    private void OpenEntryClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string url }) return;

        Shell.OpenUrl(url);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
