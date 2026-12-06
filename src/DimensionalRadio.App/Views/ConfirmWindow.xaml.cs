using System.Windows;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 主程序风格的确认弹窗：一句标题、一段说明、取消和确认。
/// 危险操作的确认都用它，不用系统 MessageBox —— owner 传对就不会被压到窗口底下。
/// </summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string message, string confirmText, bool showCancel = true)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;

        if (!showCancel)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            ConfirmButton.Margin = new Thickness(0);
            if (TryFindResource("PrimaryButton") is Style primary) ConfirmButton.Style = primary;
        }
    }

    /// <summary>模态弹一个确认框，点了确认返回 true。</summary>
    public static bool Show(Window? owner, string title, string message, string confirmText = "确定")
    {
        var window = new ConfirmWindow(title, message, confirmText, showCancel: true);
        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        return window.ShowDialog() == true;
    }

    /// <summary>主程序统一的单按钮提示弹窗，替代系统原生 MessageBox。</summary>
    public static void Alert(Window? owner, string title, string message, string okText = "知道了")
    {
        var window = new ConfirmWindow(title, message, okText, showCancel: false);
        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        window.ShowDialog();
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Close();

    private void ConfirmClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
