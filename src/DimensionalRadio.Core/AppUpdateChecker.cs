using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using DimensionalRadio.Core.Plugins;

namespace DimensionalRadio.Core;

public enum AppUpdateStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record AppUpdateResult(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? Title = null,
    string? ReleaseNotes = null,
    string? DownloadUrl = null,
    string? ErrorMessage = null);

/// <summary>
/// 主程序版本检查与在线更新日志拉取（复用全局「仓库线路」加速）。
/// </summary>
public static class AppUpdateChecker
{
    private const string Repo = "Gorden-86/DimensionalRadio";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{Repo}/releases/latest";
    private const string ReleasesListApi = $"https://api.github.com/repos/{Repo}/releases?per_page=15";
    private const string ReleasesPageUrl = $"https://github.com/{Repo}/releases";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<AppUpdateResult> CheckAsync(
        string currentVersion,
        PluginMirror mirror = PluginMirror.GitHub,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendApiWithMirrorAsync(LatestReleaseApi, currentVersion, mirror, cancellationToken);

            // 仓库刚建立尚未发布首个 Release 时返回 404，按已是最新处理。
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new AppUpdateResult(AppUpdateStatus.UpToDate, currentVersion, currentVersion);

            if (!response.IsSuccessStatusCode)
            {
                return new AppUpdateResult(AppUpdateStatus.Failed, currentVersion,
                    ErrorMessage: $"无法连接更新服务（HTTP {(int)response.StatusCode}）");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var release = JsonSerializer.Deserialize<GitHubRelease>(json, JsonOptions);
            if (release is null || string.IsNullOrWhiteSpace(release.TagName))
                return new AppUpdateResult(AppUpdateStatus.UpToDate, currentVersion, currentVersion);

            var latestText = NormalizeVersionText(release.TagName);
            if (!IsNewerVersion(currentVersion, latestText))
                return new AppUpdateResult(AppUpdateStatus.UpToDate, currentVersion, latestText);

            var notes = string.IsNullOrWhiteSpace(release.Body)
                ? "本次更新包含功能优化与问题修复。"
                : release.Body.Trim();

            return new AppUpdateResult(
                AppUpdateStatus.UpdateAvailable,
                currentVersion,
                latestText,
                string.IsNullOrWhiteSpace(release.Name) ? $"v{latestText}" : release.Name.Trim(),
                notes,
                string.IsNullOrWhiteSpace(release.HtmlUrl) ? ReleasesPageUrl : release.HtmlUrl);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppUpdateResult(AppUpdateStatus.Failed, currentVersion, ErrorMessage: "检查更新超时，请检查网络连接");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("检查更新失败", exception);
            return new AppUpdateResult(AppUpdateStatus.Failed, currentVersion, ErrorMessage: "检查更新失败，请稍后重试");
        }
    }

    /// <summary>
    /// 优先按「仓库线路」实时拉取 GitHub Releases 历史版本并拼成 Markdown；
    /// 尚无 Release 或 API 受限时，尝试按所选镜像拉取主仓 CHANGELOG.md，仍失败则返回 null 回退本地文件。
    /// </summary>
    public static async Task<string?> FetchChangelogMarkdownAsync(
        string currentVersion,
        PluginMirror mirror = PluginMirror.GitHub,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendApiWithMirrorAsync(ReleasesListApi, currentVersion, mirror, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var releases = JsonSerializer.Deserialize<List<GitHubRelease>>(json, JsonOptions);
                var published = releases?
                    .Where(r => !r.Draft && !string.IsNullOrWhiteSpace(r.TagName))
                    .ToArray();

                if (published is { Length: > 0 })
                {
                    var sections = new List<string>(published.Length);
                    foreach (var r in published)
                    {
                        var title = string.IsNullOrWhiteSpace(r.Name) ? r.TagName!.Trim() : r.Name.Trim();
                        var date = r.PublishedAt is { } dt ? $"（{dt.ToLocalTime():yyyy-MM-dd}）" : string.Empty;
                        var body = string.IsNullOrWhiteSpace(r.Body) ? "本次更新包含功能优化与问题修复。" : r.Body.Trim();
                        sections.Add($"## {title}{date}\n\n{body}");
                    }

                    return "# 更新日志\n\n" + string.Join("\n\n---\n\n", sections);
                }
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("拉取 GitHub Releases 更新日志失败，尝试拉取远端 CHANGELOG.md", exception);
        }

        // 回退按当前仓库线路拉取主仓 CHANGELOG.md（支持 jsDelivr / gh-proxy 加速）
        try
        {
            var rawUrl = mirror switch
            {
                PluginMirror.JsDelivr => $"https://cdn.jsdelivr.net/gh/{Repo}@main/CHANGELOG.md",
                PluginMirror.GhProxy => $"https://gh-proxy.com/https://raw.githubusercontent.com/{Repo}/main/CHANGELOG.md",
                _ => $"https://raw.githubusercontent.com/{Repo}/main/CHANGELOG.md"
            };
            using var req = new HttpRequestMessage(HttpMethod.Get, rawUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("DimensionalRadio", NormalizeVersionText(currentVersion)));
            using var resp = await Http.SendAsync(req, cancellationToken);
            if (resp.IsSuccessStatusCode)
            {
                var md = await resp.Content.ReadAsStringAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(md)) return md;
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("拉取远端 CHANGELOG.md 失败，回退本地文件", exception);
        }

        return null;
    }

    private static async Task<HttpResponseMessage> SendApiWithMirrorAsync(
        string apiUrl,
        string currentVersion,
        PluginMirror mirror,
        CancellationToken cancellationToken)
    {
        var candidates = mirror switch
        {
            PluginMirror.GhProxy => new[] { $"https://gh-proxy.com/{apiUrl}", apiUrl },
            PluginMirror.JsDelivr => new[] { apiUrl, $"https://gh-proxy.com/{apiUrl}" },
            _ => new[] { apiUrl }
        };

        Exception? lastError = null;
        HttpResponseMessage? lastResponse = null;

        foreach (var url in candidates)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DimensionalRadio", NormalizeVersionText(currentVersion)));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                var response = await Http.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
                {
                    lastResponse?.Dispose();
                    return response;
                }

                lastResponse?.Dispose();
                lastResponse = response;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        if (lastResponse is not null) return lastResponse;
        throw lastError ?? new HttpRequestException("无法连接更新服务");
    }

    internal static string NormalizeVersionText(string raw)
    {
        var trimmed = raw.Trim().TrimStart('v', 'V');
        var cut = trimmed.IndexOfAny(['-', '+']);
        return cut > 0 ? trimmed[..cut] : trimmed;
    }

    internal static bool IsNewerVersion(string current, string latest)
    {
        if (!Version.TryParse(NormalizeVersionText(current), out var cur)) return false;
        if (!Version.TryParse(NormalizeVersionText(latest), out var lat)) return false;
        return lat > cur;
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
    }
}
