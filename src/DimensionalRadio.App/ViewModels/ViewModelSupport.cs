using System.IO;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.ViewModels;

/// <summary>切到这一页时重新查一次库的页面。运行时的媒体状态不走这里，走 ApplyState。</summary>
public interface IRefreshable
{
    void Refresh();
}

/// <summary>
/// 把封面字节转成界面能用的冻结位图。
/// 走 BitmapImage + IgnoreColorProfile：QQ 音乐等播放器偶尔会输出带截断 EXIF 的 JPEG，
/// 用 BitmapDecoder.Create 会报 WINCODEC_ERR_STREAMREAD，走 BitmapImage 忽略色彩配置即可正常解码。
/// </summary>
internal static class ArtworkImage
{
    public static BitmapSource? Create(byte[]? bytes, int? decodePixelWidth = null)
    {
        if (bytes is not { Length: > 0 }) return null;

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (decodePixelWidth is > 0) image.DecodePixelWidth = decodePixelWidth.Value;
            image.StreamSource = stream;
            image.EndInit();
            image.StreamSource = null;
            image.Freeze();
            return image;
        }
        catch (Exception exception)
        {
            var head = BitConverter.ToString(bytes, 0, Math.Min(16, bytes.Length));
            RadioLog.Warn($"封面解码失败（{bytes.Length} 字节，头 {head}）", exception);
            return null;
        }
    }
}
