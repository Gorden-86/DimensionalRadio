using System.Text.Json;
using System.Text.Json.Serialization;
using DimensionalRadio.Core.Plugins;

namespace DimensionalRadio.Core;

/// <summary>一条赞助者致谢信息。Name 必填，Note（寄语）与 Date 选填。</summary>
public sealed record SponsorEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("note")] string? Note = null,
    [property: JsonPropertyName("date")] string? Date = null)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Note) ? Name : $"{Name} · {Note}";
    public string? TooltipText => string.IsNullOrWhiteSpace(Note) && string.IsNullOrWhiteSpace(Date)
        ? null
        : string.Join("\n", new[] { Note, Date }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>
/// 赞助者致谢名单本地副本与 GitHub 静默同步：
/// - 界面始终读取本地副本（%LocalAppData%\DimensionalRadio\sponsors-cache.json），秒开且离线可用；
/// - 每次启动时后台按「仓库线路」静默拉取主仓 sponsors.json，内容有变更才原子更新本地副本。
/// </summary>
public static class SponsorsStore
{
    private const string Repo = "Gorden-86/DimensionalRadio";
    private const string Branch = "main";
    private const string FileName = "sponsors.json";

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static string CachePath => Path.Combine(AppPaths.Root, "sponsors-cache.json");

    public static IReadOnlyList<SponsorEntry> LoadLocal()
    {
        try
        {
            if (!File.Exists(CachePath)) return [];
            var json = File.ReadAllText(CachePath);
            return Parse(json) ?? [];
        }
        catch (Exception exception)
        {
            RadioLog.Warn("读取赞助者本地副本失败", exception);
            return [];
        }
    }

    public static async Task SyncFromGitHubAsync(PluginMirror mirror, CancellationToken cancellationToken = default)
    {
        var urls = BuildCandidateUrls(mirror);
        foreach (var url in urls)
        {
            try
            {
                using var response = await Http.GetAsync(url, cancellationToken);
                if (!response.IsSuccessStatusCode) continue;

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                if (Parse(json) is null) continue;

                // 内容未变时不落盘，减少无谓磁盘写入。
                if (File.Exists(CachePath))
                {
                    var existing = await File.ReadAllTextAsync(CachePath, cancellationToken);
                    if (string.Equals(existing, json, StringComparison.Ordinal)) return;
                }

                AppPaths.EnsureCreated();
                var temp = CachePath + ".tmp";
                await File.WriteAllTextAsync(temp, json, cancellationToken);
                File.Move(temp, CachePath, overwrite: true);
                RadioLog.Info("赞助者致谢名单已从仓库更新到本地副本");
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                RadioLog.Warn($"拉取赞助者名单失败（{url}）", exception);
            }
        }
    }

    private static string[] BuildCandidateUrls(PluginMirror mirror)
    {
        var jsDelivr = $"https://cdn.jsdelivr.net/gh/{Repo}@{Branch}/{FileName}";
        var ghProxy = $"https://gh-proxy.com/https://raw.githubusercontent.com/{Repo}/{Branch}/{FileName}";
        var raw = $"https://raw.githubusercontent.com/{Repo}/{Branch}/{FileName}";

        return mirror switch
        {
            PluginMirror.JsDelivr => [jsDelivr, ghProxy, raw],
            PluginMirror.GhProxy => [ghProxy, jsDelivr, raw],
            _ => [raw, jsDelivr]
        };
    }

    private static IReadOnlyList<SponsorEntry>? Parse(string json)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<SponsorManifest>(json, JsonOptions);
            if (doc?.Sponsors is null) return null;

            return doc.Sponsors
                .Where(s => !string.IsNullOrWhiteSpace(s.Name))
                .Select(s => new SponsorEntry(s.Name.Trim(), s.Note?.Trim(), s.Date?.Trim()))
                .ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/1.0");
        return client;
    }

    private sealed class SponsorManifest
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("sponsors")] public List<SponsorEntry>? Sponsors { get; set; }
    }
}
