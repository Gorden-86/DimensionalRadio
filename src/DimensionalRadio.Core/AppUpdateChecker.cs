using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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
    string? ErrorMessage = null,
    string? AssetName = null,
    string? AssetDownloadUrl = null,
    string? ExpectedSha256 = null,
    string? ChecksumFileUrl = null)
{
    public bool HasDirectAsset => !string.IsNullOrWhiteSpace(AssetDownloadUrl) && !string.IsNullOrWhiteSpace(AssetName);
}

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
        if (string.Equals(Environment.GetEnvironmentVariable("DIMRADIO_PREVIEW_UPDATE"), "1", StringComparison.Ordinal))
        {
            return new AppUpdateResult(
                AppUpdateStatus.UpdateAvailable,
                currentVersion,
                "1.1.0",
                "次元电台 v1.1.0（预览示例）",
                "### ✨ 更新亮点\n- 新增样式包预览缩略图与一键本地导入。\n- 切歌灵动岛支持悬停原地切换曲目与播放/暂停。\n- 外观页新增「强调色跟随音乐封面主色」，桌面挂件实时同步换装。\n\n### 🛠️ 优化与修复\n- 修复较重页面切换动效偶发不明显的问题。\n- 优化部分场景切换时的内存占用。",
                ReleasesPageUrl);
        }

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

            // 优先选 .exe 安装程序，其次选 .zip 便携包。
            var asset = release.Assets?
                .Where(a => !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl) && !string.IsNullOrWhiteSpace(a.Name))
                .OrderBy(a => a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 0
                            : a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .FirstOrDefault(a =>
                    a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

            var checksumAsset = release.Assets?.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl) &&
                string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

            return new AppUpdateResult(
                AppUpdateStatus.UpdateAvailable,
                currentVersion,
                latestText,
                string.IsNullOrWhiteSpace(release.Name) ? $"v{latestText}" : release.Name.Trim(),
                notes,
                string.IsNullOrWhiteSpace(release.HtmlUrl) ? ReleasesPageUrl : release.HtmlUrl,
                AssetName: asset?.Name,
                AssetDownloadUrl: asset?.BrowserDownloadUrl,
                ExpectedSha256: ExtractSha256FromDigest(asset?.Digest),
                ChecksumFileUrl: checksumAsset?.BrowserDownloadUrl);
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

    /// <summary>
    /// 按「仓库线路」内置流式下载新版安装包到本地 updates 目录，实时汇报进度，
    /// 落盘前自动校验 SHA-256（优先使用 Release 原生 digest，缺失时自动拉取 SHA256SUMS.txt）。
    /// </summary>
    public static async Task<string> DownloadUpdateAsync(
        string assetUrl,
        string fileName,
        PluginMirror mirror,
        IProgress<double>? progress = null,
        string? expectedSha256 = null,
        string? checksumFileUrl = null,
        CancellationToken cancellationToken = default)
    {
        var updatesDir = Path.Combine(AppPaths.Root, "updates");
        Directory.CreateDirectory(updatesDir);
        var safeName = Path.GetFileName(fileName);
        var targetPath = Path.Combine(updatesDir, safeName);
        var tempPath = targetPath + ".downloading";

        var expected = NormalizeSha256(expectedSha256);
        if (expected is null && !string.IsNullOrWhiteSpace(checksumFileUrl))
            expected = await TryFetchExpectedSha256Async(checksumFileUrl, safeName, mirror, cancellationToken);

        var candidates = mirror switch
        {
            PluginMirror.GhProxy => new[] { $"https://gh-proxy.com/{assetUrl}", assetUrl },
            PluginMirror.JsDelivr => new[] { $"https://gh-proxy.com/{assetUrl}", assetUrl },
            _ => new[] { assetUrl }
        };

        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/1.0");

        Exception? lastError = null;
        foreach (var url in candidates)
        {
            try
            {
                using var response = await downloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = new HttpRequestException($"HTTP {(int)response.StatusCode}");
                    continue;
                }

                var total = response.Content.Headers.ContentLength ?? -1L;
                await using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var local = File.Create(tempPath))
                {
                    var buffer = new byte[81920];
                    long copied = 0;
                    int read;
                    while ((read = await remote.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        copied += read;
                        if (total > 0) progress?.Report(Math.Clamp((double)copied / total, 0, 1));
                    }
                }

                if (expected is not null)
                {
                    var actual = await ComputeFileSha256Async(tempPath, cancellationToken);
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                        throw new InvalidDataException($"安装包 SHA-256 校验未通过，已拦截（期望 {expected[..12]}…，实际 {actual[..12]}…）");
                    }
                }

                File.Move(tempPath, targetPath, overwrite: true);
                progress?.Report(1.0);
                return targetPath;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
            }
        }

        throw lastError ?? new HttpRequestException("下载更新失败");
    }

    private static async Task<string?> TryFetchExpectedSha256Async(
        string checksumUrl,
        string targetFileName,
        PluginMirror mirror,
        CancellationToken cancellationToken)
    {
        var candidates = mirror switch
        {
            PluginMirror.GhProxy or PluginMirror.JsDelivr => new[] { $"https://gh-proxy.com/{checksumUrl}", checksumUrl },
            _ => new[] { checksumUrl }
        };

        foreach (var url in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("DimensionalRadio/1.0");
                using var resp = await Http.SendAsync(req, cancellationToken);
                if (!resp.IsSuccessStatusCode) continue;

                var text = await resp.Content.ReadAsStringAsync(cancellationToken);
                var parsed = ParseSha256FromChecksumFile(text, targetFileName);
                if (parsed is not null) return parsed;
            }
            catch
            {
            }
        }

        return null;
    }

    public static string? ExtractSha256FromDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        var trimmed = digest.Trim();
        const string prefix = "sha256:";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[prefix.Length..];
        return NormalizeSha256(trimmed);
    }

    public static string? ParseSha256FromChecksumFile(string content, string fileName)
    {
        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 65) continue;

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var hash = NormalizeSha256(parts[0]);
            var name = parts[^1].TrimStart('*');
            if (hash is not null && string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                return hash;
        }
        return null;
    }

    private static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        return s.Length == 64 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')) ? s : null;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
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

    public static bool IsNewerVersion(string current, string latest)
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
        [JsonPropertyName("assets")] public List<GitHubReleaseAsset>? Assets { get; set; }
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }
}
