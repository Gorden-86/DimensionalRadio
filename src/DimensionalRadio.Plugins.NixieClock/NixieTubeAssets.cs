using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.Plugins.NixieClock;

/// <summary>
/// 管子贴图：0-9 十个数字加冒号，全是 Asterecho/Nixie 的真管照片，嵌在插件 DLL 里。
/// 照片是黑底，直接贴到透明窗口会顶出一块黑方块，所以加载时按亮度键控：
/// 越亮越不透明，黑底隐掉，玻璃和光晕的暗部留成半透明。
/// 全部冻结缓存，同一个 DLL 生命周期里每张图只处理一次。
/// </summary>
internal static class NixieTubeAssets
{
    /// <summary>管子照片的宽高比，摆管子时按显示高度换算宽度用。</summary>
    public const double AspectRatio = 104.0 / 307.0;

    private static readonly object _gate = new();
    private static readonly Dictionary<string, ImageSource> _cache = [];

    public static ImageSource Digit(int digit) => Load($"assets.{Math.Clamp(digit, 0, 9)}.png");

    /// <summary>冒号管。照片里的小圆点原本落在管子右下像颗小数点，把它挪到正中才读得出是分隔符。</summary>
    public static ImageSource Colon => _colon.Value;

    /// <summary>熄灭的暗管：8 号照片灯丝最多，压低透明度垫底最像一颗没点亮的管。</summary>
    public static ImageSource Unlit => Load("assets.8.png");

    private static readonly Lazy<ImageSource> _colon = new(MakeColon, LazyThreadSafetyMode.ExecutionAndPublication);

    private static ImageSource MakeColon()
    {
        var assembly = typeof(NixieTubeAssets).Assembly;
        using var stream = assembly.GetManifestResourceStream($"{assembly.GetName().Name}.assets.colon.png")
            ?? throw new InvalidOperationException("插件程序集里没有资源 assets.colon.png");
        var pixels = KeyedPixels(stream, out var width, out var height, out var stride, out var dpiX, out var dpiY);
        return ToBitmap(CenterDot(pixels, width, height), width, height, stride, dpiX, dpiY);
    }

    private static ImageSource Load(string name)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(name, out var hit)) return hit;

            var assembly = typeof(NixieTubeAssets).Assembly;
            using var stream = assembly.GetManifestResourceStream($"{assembly.GetName().Name}.{name}")
                ?? throw new InvalidOperationException($"插件程序集里没有资源 {name}");
            var pixels = KeyedPixels(stream, out var width, out var height, out var stride, out var dpiX, out var dpiY);
            var keyed = ToBitmap(pixels, width, height, stride, dpiX, dpiY);
            _cache[name] = keyed;
            return keyed;
        }
    }

    /// <summary>加载照片并做黑底键控：透明度取像素最亮通道，颜色按透明度预乘，输出 Pbgra32。</summary>
    private static byte[] KeyedPixels(Stream stream, out int width, out int height, out int stride, out double dpiX, out double dpiY)
    {
        var photo = new BitmapImage();
        photo.BeginInit();
        photo.CacheOption = BitmapCacheOption.OnLoad;
        photo.StreamSource = stream;
        photo.EndInit();

        // 统一转 Bgra32 再动像素，免得照片本身带别的格式。
        var converted = new FormatConvertedBitmap(photo, PixelFormats.Bgra32, null, 0);
        width = converted.PixelWidth;
        height = converted.PixelHeight;
        stride = width * 4;
        dpiX = photo.DpiX;
        dpiY = photo.DpiY;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            // BGRA 排布：+0 蓝 +1 绿 +2 红。亮度就看最大的通道。
            var bright = Math.Max(pixels[offset], Math.Max(pixels[offset + 1], pixels[offset + 2]));
            pixels[offset + 3] = (byte)bright;
            if (bright == 0) continue;

            // 照片颜色没预乘过，转 Pbgra32 前自己乘上 alpha。
            var ratio = bright / 255f;
            pixels[offset] = (byte)(pixels[offset] * ratio);
            pixels[offset + 1] = (byte)(pixels[offset + 1] * ratio);
            pixels[offset + 2] = (byte)(pixels[offset + 2] * ratio);
        }
        return pixels;
    }

    private static ImageSource ToBitmap(byte[] pixels, int width, int height, int stride, double dpiX, double dpiY)
    {
        var result = new WriteableBitmap(width, height, dpiX, dpiY, PixelFormats.Pbgra32, null);
        result.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        result.Freeze();
        return result;
    }

    /// <summary>
    /// 把点管的小圆点垂直挪到管子正中。点本身是照片原像素，光晕跟着走，水平位置不动，
    /// 只换高度——右下角的小数点读起来像 0.41.22，正中的圆点才是时：分：秒的分隔符。
    /// </summary>
    private static byte[] CenterDot(byte[] pixels, int width, int height)
    {
        // 先摸全图最亮的 alpha，点是最亮的区域；拿它的一部分当门槛，
        // 免得管子玻璃的暗纹被框进包围盒。
        var peak = 0;
        for (var offset = 3; offset < pixels.Length; offset += 4)
        {
            if (pixels[offset] > peak) peak = pixels[offset];
        }

        var threshold = Math.Max(30, peak * 0.4);
        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (pixels[(y * width + x) * 4 + 3] < threshold) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        var result = new byte[pixels.Length];
        if (maxX < 0) return result;

        var dotHeight = maxY - minY + 1;
        var centerY = height / 2 - dotHeight / 2;

        for (var y = minY; y <= maxY; y++)
        {
            var rowLength = (maxX - minX + 1) * 4;
            var source = (y * width + minX) * 4;
            Array.Copy(pixels, source, result, ((centerY + y - minY) * width + minX) * 4, rowLength);
        }
        return result;
    }
}
