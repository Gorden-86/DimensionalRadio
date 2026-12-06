using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Telemetry;

/// <summary>
/// 极简匿名使用统计（Umami Cloud /api/send）：
/// - 使用本地随机生成的统一匿名 ID（payload.id），支持跨天/跨网络准确去重并将启动与崩溃关联；
/// - 零第三方 SDK、完全异步、超时或断网静默忽略，绝不阻塞启动；
/// - url 设为 /v/{版本号}，在 Umami 首页「页面」栏直接查看各版本分布。
/// </summary>
public static partial class UmamiTelemetry
{
    private const string Endpoint = "https://cloud.umami.is/api/send";
    private const string WebsiteId = "74e4c996-e782-49b7-b018-664fbe78d359";
    private const string Hostname = "dimensionalradio.app";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        // Umami 要求标准浏览器 User-Agent，否则会被判定为爬虫静默丢弃。
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    /// <summary>确保本地已生成统一匿名随机 ID（不绑定硬件或账号，清空数据目录即重置）。</summary>
    public static string EnsureClientId(SettingsStore store)
    {
        if (!string.IsNullOrWhiteSpace(store.Current.AnonymousClientId))
            return store.Current.AnonymousClientId;

        var id = Guid.NewGuid().ToString("N");
        store.Current.AnonymousClientId = id;
        store.Save(store.Current);
        return id;
    }

    /// <summary>异步上报一次匿名启动记录；用户关闭统计时直接返回，不产生任何网络请求。</summary>
    public static void TrackAppStarted(SettingsStore store, string appVersion, string screenResolution)
    {
        if (!store.Current.TelemetryEnabled) return;

        var id = EnsureClientId(store);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{appVersion}",
                title = $"DimensionalRadio v{appVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                screen = screenResolution,
                referrer = "",
                id
            }
        };

        SendAsync(payload);
    }

    /// <summary>异步上报一次脱敏后的未处理异常摘要（同一匿名 ID，便于在事件栏排查高频崩溃）。</summary>
    public static void TrackError(SettingsStore store, string appVersion, Exception exception)
    {
        if (!store.Current.TelemetryEnabled) return;

        var id = EnsureClientId(store);
        var sanitized = SanitizeMessage(exception.Message);
        var payload = new
        {
            type = "event",
            payload = new
            {
                website = WebsiteId,
                hostname = Hostname,
                url = $"/v/{appVersion}",
                title = $"DimensionalRadio v{appVersion}",
                language = CultureInfo.CurrentUICulture.Name,
                referrer = "",
                id,
                name = "app_error",
                data = new
                {
                    version = appVersion,
                    os = Environment.OSVersion.Version.ToString(),
                    type = exception.GetType().Name,
                    source = exception.Source ?? string.Empty,
                    message = sanitized
                }
            }
        };

        SendAsync(payload);
    }

    private static void SendAsync(object body)
    {
        var json = JsonSerializer.Serialize(body);
        _ = Task.Run(async () =>
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await Http.PostAsync(Endpoint, content);
                if (!response.IsSuccessStatusCode)
                    RadioLog.Info($"[统计] Umami 上报未成功：HTTP {(int)response.StatusCode}");
            }
            catch
            {
                // 网络不可达或超时静默忽略，不影响主程序任何行为
            }
        });
    }

    /// <summary>剥离盘符路径与用户名，并截断过长文本，避免异常消息泄露任何本地隐私。</summary>
    private static string SanitizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var clean = WindowsPathRegex().Replace(message, "<path>");
        clean = clean.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 160 ? clean[..160] + "…" : clean;
    }

    [GeneratedRegex(@"[A-Za-z]:\\[^\s""'<>|]+")]
    private static partial Regex WindowsPathRegex();
}
