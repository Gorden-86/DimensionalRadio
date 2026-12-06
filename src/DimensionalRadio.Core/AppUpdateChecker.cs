using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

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
/// 检查主程序 GitHub Releases 最新版本。
/// 仅在用户主动点击「检查更新」时请求，零后台轮询、零外部依赖。
/// </summary>
public static class AppUpdateChecker
{
    private const string LatestReleaseApi = "https://api.github.com/repos/Gorden-86/DimensionalRadio/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/Gorden-86/DimensionalRadio/releases";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<AppUpdateResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DimensionalRadio", NormalizeVersionText(currentVersion)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await Http.SendAsync(request, cancellationToken);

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
            var isNewer = IsNewerVersion(currentVersion, latestText);

            if (!isNewer)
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
    }
}
