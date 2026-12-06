using System.Windows;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 开发者选项的小窗：两个调试开关，从关于页连点五次开发者名字进来。
/// </summary>
public partial class DeveloperWindow : Window
{
    public DeveloperWindow()
    {
        InitializeComponent();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
