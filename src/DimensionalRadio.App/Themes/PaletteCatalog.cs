using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Themes;

namespace DimensionalRadio.App.Themes;

/// <summary>一套配色。颜色键和样式包共用一张表。</summary>
internal sealed record PaletteDefinition(
    string Id,
    string Label,
    int Order,
    IReadOnlyDictionary<string, string> Colors);

/// <summary>
/// 内置配色的来源：Assets/palettes 目录，一套一个 JSON。
/// 想加一套就丢个文件进去，想删一套就把文件删掉，代码不用动。
/// </summary>
internal static class PaletteCatalog
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    private static IReadOnlyList<PaletteDefinition>? _all;

    public static IReadOnlyList<PaletteDefinition> All => _all ??= Load();

    public static string Root => Path.Combine(AppContext.BaseDirectory, "Assets", "palettes");

    public static PaletteDefinition Require(string id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new PaletteException($"没有叫「{id}」的配色");

    /// <summary>把一套配色变成能直接塞进 MergedDictionaries 的字典。</summary>
    public static ResourceDictionary Build(string id) => Build(Require(id));

    public static ResourceDictionary Build(PaletteDefinition palette)
    {
        var dictionary = new ResourceDictionary();

        foreach (var (key, value) in palette.Colors)
        {
            // 键不认识就跳过，别让一个拼错的键把整个界面搞崩。
            if (!ThemePackage.ColorKeys.Contains(key, StringComparer.Ordinal)) continue;

            dictionary[key] = new SolidColorBrush(ParseColor(value));
        }

        return dictionary;
    }

    public static SolidColorBrush BrushOf(PaletteDefinition palette, string key) =>
        new(ParseColor(palette.Colors[key]));

    private static Color ParseColor(string value) =>
        ColorConverter.ConvertFromString(value) is Color color
            ? color
            : throw new PaletteException($"颜色值不认识：{value}");

    private static IReadOnlyList<PaletteDefinition> Load()
    {
        var palettes = new List<PaletteDefinition>();

        if (Directory.Exists(Root))
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*.json"))
            {
                var palette = Read(file);
                if (palette is not null) palettes.Add(palette);
            }
        }

        if (palettes.Count == 0)
        {
            // 用户把配色文件全清了也得能开起来，用内置这份顶上去。
            RadioLog.Warn($"配色目录里一个文件都没有，先用内置默认配色：{Root}");
            return [Fallback];
        }

        return palettes.OrderBy(palette => palette.Order).ToArray();
    }

    private static PaletteDefinition? Read(string file)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<PaletteEntry>(File.ReadAllText(file), Options);

            if (entry?.Id is null || entry.Label is null) return null;

            return new PaletteDefinition(
                entry.Id,
                entry.Label,
                entry.Order <= 0 ? 99 : entry.Order,
                entry.Colors ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            RadioLog.Warn($"配色文件读不出来，跳过：{Path.GetFileName(file)}", exception);
            return null;
        }
    }

    /// <summary>兜底的那一套。只在配色目录空了或者全读不出来时用。</summary>
    private static readonly PaletteDefinition Fallback = new(
        "Dark", "暗夜靛蓝", 0,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BgBrush"] = "#101116",
            ["PanelBrush"] = "#191B23",
            ["PanelAltBrush"] = "#222530",
            ["TextBrush"] = "#F1F1F5",
            ["MutedBrush"] = "#9295A3",
            ["AccentBrush"] = "#8B9CF6",
            ["AccentSoftBrush"] = "#2A8B9CF6",
            ["BorderBrush"] = "#2D303C",
            ["DangerBrush"] = "#E0787D",
            ["OkBrush"] = "#7BC49A",
            ["HoverBrush"] = "#14FFFFFF",
            ["TrackBrush"] = "#1FFFFFFF",
            ["ScrollThumbBrush"] = "#3A3E4C",
            ["ScrollThumbHoverBrush"] = "#4A4F60",
            ["OnAccentBrush"] = "#0E0F14"
        });

    private sealed class PaletteEntry
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("order")] public int Order { get; set; }
        [JsonPropertyName("colors")] public Dictionary<string, string>? Colors { get; set; }
    }
}

public sealed class PaletteException(string message) : Exception(message);
