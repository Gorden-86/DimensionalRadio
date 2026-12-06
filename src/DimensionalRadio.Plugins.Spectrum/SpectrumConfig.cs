namespace DimensionalRadio.Plugins.Spectrum;

using System.IO;
using System.Windows.Media;
using DimensionalRadio.Plugins.Shared;

/// <summary>面板的摆放位置。拖过之后位置就是自己的，这个设置只管还没拖过时的初始落点。</summary>
internal enum SpectrumAnchor
{
    BottomCenter,
    TopCenter
}

/// <summary>一份解析完的显示配置。窗口只认它，设置字符串到数值的换算都在插件入口做完。</summary>
internal sealed record SpectrumConfig(
    SpectrumStyle Style,
    int Bands,
    double HeightDip,
    int SensitivityPercent,
    Color Foreground,
    bool ShowPeakMarkers,
    SpectrumAnchor Anchor,
    bool Locked,
    bool ShowFrame,
    bool ClickThrough,
    bool Immersive,
    bool PinToDesktop = false);

/// <summary>频谱样式和几何参数的档位约束，AF Media Bar 的原值。</summary>
internal static class SpectrumRules
{
    public const int MaximumBandCount = 32;
    public const int MinimumBandCount = 12;
    public const int DefaultBandCount = 16;

    public const double MinimumHeightDip = 20;
    public const double MaximumHeightDip = 56;
    public const double DefaultHeightDip = 40;

    public const int MinimumSensitivityPercent = 10;
    public const int MaximumSensitivityPercent = 400;
    public const int DefaultSensitivityPercent = 100;

    /// <summary>把柱数夹回档位。</summary>
    public static int ClampBandCount(int value) => Math.Clamp(value, MinimumBandCount, MaximumBandCount);

    /// <summary>高度吸附到 4 DIP 的网格再夹取，跟设置选项的档位一致。</summary>
    public static double SnapHeightDip(double value)
    {
        if (!double.IsFinite(value)) return DefaultHeightDip;

        var snapped = Math.Round(value / 4, MidpointRounding.AwayFromZero) * 4;
        return Math.Clamp(snapped, MinimumHeightDip, MaximumHeightDip);
    }

    /// <summary>灵敏度吸附到整十再夹取。</summary>
    public static int SnapSensitivityPercent(int value)
    {
        var snapped = (int)Math.Round(value / 10d, MidpointRounding.AwayFromZero) * 10;
        return Math.Clamp(snapped, MinimumSensitivityPercent, MaximumSensitivityPercent);
    }

    /// <summary>默认柱色：白。颜色来源解析失败时都回这里，面板永远不该变透明。</summary>
    public static Color DefaultColor => Colors.White;

    /// <summary>按设置字符串解析样式，认不出的回到面积曲线。</summary>
    public static SpectrumStyle ParseStyle(string value) => value switch
    {
        "柱状" => SpectrumStyle.Bars,
        "对称柱状" => SpectrumStyle.MirroredBars,
        "像素柱" => SpectrumStyle.PixelBars,
        "波形" => SpectrumStyle.Waveform,
        "光点" => SpectrumStyle.Dots,
        "面积" => SpectrumStyle.Area,
        _ => SpectrumStyle.Area
    };

    /// <summary>解析 #RRGGBB / #AARRGGBB，格式不对就回白色，别让用户写错一个字母面板变透明。</summary>
    public static Color ParseColor(string value)
    {
        var text = value.Trim();
        try
        {
            if (text.StartsWith('#'))
            {
                return (Color)ColorConverter.ConvertFromString(text);
            }

            return (Color)ColorConverter.ConvertFromString($"#{text}");
        }
        catch (FormatException)
        {
            return Colors.White;
        }
    }
}

/// <summary>插件自己的日志出口。宿主上下文初始化之前也可能要记一条，先用静态落盘。</summary>
internal static class RadioLogs
{
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? exception = null) => Write("WARN", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DimensionalRadio", "logs");
            Directory.CreateDirectory(directory);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [桌面频谱] {message}" +
                       (exception is null ? "" : $" {exception.GetType().Name}: {exception.Message}") + Environment.NewLine;
            lock (Gate)
            {
                File.AppendAllText(Path.Combine(directory, $"radio-{DateTime.Now:yyyyMMdd}.log"), line);
            }
        }
        catch
        {
            // 日志写不进去就算了，别让日志问题影响面板本身。
        }
    }
}
