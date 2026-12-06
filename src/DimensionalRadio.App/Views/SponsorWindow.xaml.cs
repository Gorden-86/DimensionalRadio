using System.Windows;

namespace DimensionalRadio.App.Views;

/// <summary>赞助我们窗口：展示项目开发历程、维护成本与支持方式。</summary>
public partial class SponsorWindow : Window
{
    private const string RepoUrl = "https://github.com/Gorden-86/DimensionalRadio-Plugins";

    public SponsorWindow()
    {
        InitializeComponent();
    }

    private void OpenRepoClicked(object sender, RoutedEventArgs e) => Shell.OpenUrl(RepoUrl);

    private void CopyRepoClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(RepoUrl);
            CopyRepoBtn.Content = "已复制地址";
        }
        catch
        {
        }
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
