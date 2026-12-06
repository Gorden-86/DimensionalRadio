using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 扫码登录弹窗。生成二维码、每两秒轮询一次，成功后把凭据交给回调，由调用方存进设置。
/// 二维码过期自动换一张新的。
/// </summary>
public partial class QrLoginWindow : Window
{
    private readonly ILoginPlugin _plugin;
    private readonly Action<string> _onSuccess;
    private readonly CancellationTokenSource _cts = new();

    public QrLoginWindow(ILoginPlugin plugin, Action<string> onSuccess)
    {
        InitializeComponent();

        _plugin = plugin;
        _onSuccess = onSuccess;

        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private async Task RunAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var session = await _plugin.BeginLoginAsync(_cts.Token);
                ShowQr(session);

                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(2000, _cts.Token);

                    var result = await _plugin.PollLoginAsync(session, _cts.Token);
                    StatusText.Text = result.Message;

                    switch (result.State)
                    {
                        case QrLoginState.Success:
                            if (!string.IsNullOrEmpty(result.Credential)) _onSuccess(result.Credential);
                            DialogResult = true;
                            return;
                        case QrLoginState.Expired:
                            StatusText.Text = "二维码过期，正在换一张…";
                            await Task.Delay(1000, _cts.Token);
                            break;
                        case QrLoginState.Failed:
                            DialogResult = false;
                            return;
                    }

                    if (result.State != QrLoginState.Waiting && result.State != QrLoginState.Scanned)
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 用户关了窗口。
        }
        catch (Exception exception)
        {
            RadioLog.Warn("扫码登录出错", exception);
            StatusText.Text = $"出错：{exception.Message}";
        }
    }

    private void ShowQr(QrLoginSession session)
    {
        var bitmap = new BitmapImage();
        using var stream = new MemoryStream(session.QrPng);

        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();

        QrImage.Source = bitmap;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => DialogResult = false;
}
