using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App;

/// <summary>
/// 统一的封面主强调色提取器（全程序唯一实现）：
/// 把封面缩到 ≤64px，用 4-bit 量化（16×16×16）RGB 直方图按彩度平方加权取峰值，
/// 再按深色界面适配提亮与微去饱和，保证频谱、媒体卡片等所有插件拿到完全一致的强调色。
/// </summary>
internal static class CoverAccentExtractor
{
    private const int MaximumSampleSize = 64;

    private static readonly object CacheLock = new();
    private static byte[]? _lastBytes;
    private static string? _lastHex;

    /// <summary>提取封面主强调色（#RRGGBB），带字节级缓存，同一首歌只算一次。</summary>
    public static string? ExtractHex(byte[]? coverBytes)
    {
        if (coverBytes is not { Length: > 0 })
        {
            lock (CacheLock)
            {
                _lastBytes = null;
                _lastHex = null;
            }
            return null;
        }

        lock (CacheLock)
        {
            if (ReferenceEquals(coverBytes, _lastBytes)) return _lastHex;
            if (_lastBytes is not null && coverBytes.AsSpan().SequenceEqual(_lastBytes))
            {
                _lastBytes = coverBytes;
                return _lastHex;
            }
        }

        var color = ExtractColor(coverBytes);
        var hex = color is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : null;

        lock (CacheLock)
        {
            _lastBytes = coverBytes;
            _lastHex = hex;
        }

        return hex;
    }

    private static Color? ExtractColor(byte[] coverBytes)
    {
        try
        {
            var source = ArtworkImage.Create(coverBytes, MaximumSampleSize);
            if (source is null) return null;

            var formatted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var width = formatted.PixelWidth;
            var height = formatted.PixelHeight;
            if (width <= 0 || height <= 0) return null;

            var stride = width * 4;
            var pixels = new byte[height * stride];
            formatted.CopyPixels(pixels, stride, 0);

            if (FindHistogramPeak(pixels, width, height) is not { } peak) return null;
            return AdjustForDarkTheme(peak);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 4-bit 量化 RGB 直方图峰值：跳过透明、低彩度灰、过暗与过亮像素，
    /// 按彩度平方加权累计，取权重最高的色格中心。固定步长确定性采样，同图必同色。
    /// </summary>
    private static Color? FindHistogramPeak(ReadOnlySpan<byte> pixels, int width, int height)
    {
        const int quantBits = 4;
        const int bins = 1 << quantBits;
        var histogram = new int[bins * bins * bins];

        var pixelCount = width * height;
        var step = pixelCount > 1000 ? 2 : 1;

        for (var i = 0; i < pixelCount; i += step)
        {
            var offset = i * 4;
            var b = pixels[offset];
            var g = pixels[offset + 1];
            var r = pixels[offset + 2];
            var a = pixels[offset + 3];
            if (a < 128) continue;

            var rf = r / 255f;
            var gf = g / 255f;
            var bf = b / 255f;
            var max = MathF.Max(rf, MathF.Max(gf, bf));
            var min = MathF.Min(rf, MathF.Min(gf, bf));
            var chroma = max - min;
            var lightness = (max + min) / 2f;
            if (chroma < 0.15f || lightness < 0.15f || lightness > 0.85f) continue;

            var weight = chroma * chroma;
            var ri = r >> (8 - quantBits);
            var gi = g >> (8 - quantBits);
            var bi = b >> (8 - quantBits);
            histogram[ri * bins * bins + gi * bins + bi] += (int)(weight * 100);
        }

        var peakIndex = 0;
        for (var index = 1; index < histogram.Length; index++)
        {
            if (histogram[index] > histogram[peakIndex]) peakIndex = index;
        }

        if (histogram[peakIndex] == 0) return null;

        var peakR = peakIndex / (bins * bins);
        var peakG = (peakIndex / bins) % bins;
        var peakB = peakIndex % bins;
        var halfBin = 1 << (8 - quantBits - 1);
        return Color.FromArgb(
            255,
            (byte)((peakR << (8 - quantBits)) + halfBin),
            (byte)((peakG << (8 - quantBits)) + halfBin),
            (byte)((peakB << (8 - quantBits)) + halfBin));
    }

    /// <summary>深色桌面适配：亮度抬至 0.75 以上并统一去饱和 35%，保留原色相同时清晰醒目。</summary>
    private static Color AdjustForDarkTheme(Color color)
    {
        var r = ToLinear(color.R);
        var g = ToLinear(color.G);
        var b = ToLinear(color.B);

        var luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        var targetLuminance = Math.Max(luminance, 0.75);
        var scale = targetLuminance / Math.Max(0.0001, luminance);
        r *= scale;
        g *= scale;
        b *= scale;

        const double desaturation = 0.35;
        var newLuminance = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        r += (newLuminance - r) * desaturation;
        g += (newLuminance - g) * desaturation;
        b += (newLuminance - b) * desaturation;
        return Color.FromArgb(color.A, ToGamma(r), ToGamma(g), ToGamma(b));
    }

    private static double ToLinear(byte value) => Math.Pow(value / 255.0, 2.2);

    private static byte ToGamma(double value) =>
        (byte)Math.Clamp(Math.Pow(value, 1.0 / 2.2) * 255.0, 0, 255);
}
