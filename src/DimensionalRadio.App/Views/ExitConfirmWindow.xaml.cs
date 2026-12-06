using System.Windows;

namespace DimensionalRadio.App.Views;

public enum ExitChoice
{
    Cancel,
    Tray,
    Exit
}

/// <summary>
/// 关窗口前的确认。别人以为点右上角就退了，其实还在后台放着壁纸，
/// 所以这里把三条路摆明白，别让它在任务栏里留个影子。
/// </summary>
public partial class ExitConfirmWindow : Window
{
    private ExitChoice _choice = ExitChoice.Cancel;

    public ExitConfirmWindow()
    {
        InitializeComponent();
    }

    public static ExitChoice Ask(Window owner)
    {
        var dialog = new ExitConfirmWindow { Owner = owner };
        dialog.ShowDialog();
        return dialog._choice;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Close();

    private void TrayClicked(object sender, RoutedEventArgs e)
    {
        _choice = ExitChoice.Tray;
        Close();
    }

    private void ExitClicked(object sender, RoutedEventArgs e)
    {
        _choice = ExitChoice.Exit;
        Close();
    }
}
