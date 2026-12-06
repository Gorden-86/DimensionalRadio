using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Themes;

/// <summary>
/// 一个样式包。它只描述"长什么样"，不含可执行代码。
///
/// 三类内容：
/// - <see cref="Colors"/>：界面配色，键和 Styles/Palette.*.xaml 里的一致；
/// - <see cref="BackgroundPath"/>：窗口背景图，铺满并压暗，不影响可读性；
/// - <see cref="Icons"/>：左侧导航自定义图标（键名对应 home / nowplaying / library / plugins / settings，未填则沿用默认字体图标）。
/// </summary>
public sealed record ThemePackage(
    string Id,
    string Name,
    string Version,
    string Author,
    string Directory,
    IReadOnlyDictionary<string, string> Colors,
    string? BackgroundPath,
    IReadOnlyDictionary<string, string> Icons,
    string? PreviewPath = null)
{
    /// <summary>带有背景图或自定义导航图标时按完整主题大卡展示，仅含颜色则归入纯配色区。</summary>
    public bool IsRichTheme => BackgroundPath is not null || Icons.Count > 0;

    /// <summary>外观页缩略图：优先用单独声明的 preview，未提供时回退 background。</summary>
    public string? EffectivePreviewPath => PreviewPath ?? BackgroundPath;

    /// <summary>配色字典能认的键，多一个少一个都会在加载时被挑出来。</summary>
    public static readonly string[] ColorKeys =
    [
        "BgBrush", "PanelBrush", "PanelAltBrush", "TextBrush", "MutedBrush",
        "AccentBrush", "AccentSoftBrush", "BorderBrush", "DangerBrush", "OkBrush",
        "HoverBrush", "TrackBrush", "ScrollThumbBrush", "ScrollThumbHoverBrush", "OnAccentBrush"
    ];
}

public sealed class ThemePackageException(string message) : Exception(message);

/// <summary>从目录里读 theme.json。读不出来就返回 null，界面按"没有这个包"处理。</summary>
public static class ThemePackageLoader
{
    public const string ManifestName = "theme.json";

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static ThemePackage? Load(string directory)
    {
        var manifestPath = Path.Combine(directory, ManifestName);
        if (!File.Exists(manifestPath)) return null;

        ThemeManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ThemeManifest>(File.ReadAllText(manifestPath), Options);
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            RadioLog.Warn($"样式包清单读不出来：{manifestPath}", exception);
            return null;
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Name)) return null;

        var id = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var background = ResolveAsset(directory, manifest.Background);
        var preview = ResolveAsset(directory, manifest.Preview);
        var icons = manifest.Icons is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : manifest.Icons
                .Where(pair => ResolveAsset(directory, pair.Value) is not null)
                .ToDictionary(pair => pair.Key, pair => ResolveAsset(directory, pair.Value)!, StringComparer.OrdinalIgnoreCase);

        return new ThemePackage(
            id,
            manifest.Name,
            // 老包没写版本号，按 0 算，清单里有新版本时就能提示更新。
            string.IsNullOrWhiteSpace(manifest.Version) ? "0.0.0" : manifest.Version,
            manifest.Author ?? "匿名",
            directory,
            manifest.Colors ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            background,
            icons,
            preview);
    }

    /// <summary>包里的相对路径不能跑出包目录。</summary>
    private static string? ResolveAsset(string directory, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;

        var root = Path.GetFullPath(directory);
        var full = Path.GetFullPath(Path.Combine(root, relative));

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;

        return full;
    }

    private sealed class ThemeManifest
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("author")] public string? Author { get; set; }
        [JsonPropertyName("colors")] public Dictionary<string, string>? Colors { get; set; }
        [JsonPropertyName("background")] public string? Background { get; set; }
        [JsonPropertyName("preview")] public string? Preview { get; set; }
        [JsonPropertyName("icons")] public Dictionary<string, string>? Icons { get; set; }
    }
}
