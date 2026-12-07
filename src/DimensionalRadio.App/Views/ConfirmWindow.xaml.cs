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

    /// <summary>轻量单行输入弹窗（如导出 .drpack 时选填作者署名），点确认返回 true。</summary>
    public static bool TryPrompt(
        Window? owner,
        string title,
        string message,
        string initialValue,
        out string value,
        string confirmText = "继续")
    {
        var window = new ConfirmWindow(title, message, confirmText, showCancel: true);
        if (window.TryFindResource("PrimaryButton") is Style primary) window.ConfirmButton.Style = primary;
        window.InputBox.Visibility = Visibility.Visible;
        window.InputBox.Text = initialValue;
        window.Loaded += (_, _) =>
        {
            window.InputBox.Focus();
            window.InputBox.SelectAll();
        };

        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (window.ShowDialog() == true)
        {
            value = window.InputBox.Text.Trim();
            return true;
        }

        value = initialValue;
        return false;
    }

    /// <summary>导出 .drpack 时的作者 + 版本双栏轻量输入弹窗。</summary>
    public static bool TryPromptPackMeta(
        Window? owner,
        string initialAuthor,
        string initialVersion,
        out string author,
        out string version)
    {
        var window = new ConfirmWindow("作品包信息", "打包作者署名（留空则匿名，导入预览时展示）：", "选择保存位置", showCancel: true);
        if (window.TryFindResource("PrimaryButton") is Style primary) window.ConfirmButton.Style = primary;

        window.InputBox.Visibility = Visibility.Visible;
        window.InputBox.Text = initialAuthor;

        window.SecondaryInputLabel.Text = "作品包版本号（如 1.0，可留空）：";
        window.SecondaryInputBox.Text = initialVersion;
        window.SecondaryInputPanel.Visibility = Visibility.Visible;

        window.Loaded += (_, _) =>
        {
            window.InputBox.Focus();
            window.InputBox.SelectAll();
        };

        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (window.ShowDialog() == true)
        {
            author = window.InputBox.Text.Trim();
            version = window.SecondaryInputBox.Text.Trim();
            return true;
        }

        author = initialAuthor;
        version = initialVersion;
        return false;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Close();

    private void ConfirmClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
