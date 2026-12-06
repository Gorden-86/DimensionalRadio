using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Plugins;

/// <summary>插件清单里的一条。字段都在清单里，客户端不做二次补全。</summary>
public sealed record PluginEntry(
    string Id,
    string Name,
    string Description,
    string Author,
    string Version,
    string Kind,
    string Homepage,
    string? DownloadUrl = null,
    string? Md5 = null,
    string? File = null,
    string? FileMd5 = null,
    IReadOnlyList<PluginDependency>? Deps = null,
    string? Notes = null,
    string? InstallTo = null,
    string? License = null,
    bool Recommended = false,
    string? TermsOfUse = null,
    string? PrivacyPolicy = null)
{
    /// <summary>清单里是否声明了使用协议或隐私政策（安装前需要用户阅读并同意）。</summary>
    public bool HasLegalNotice =>
        !string.IsNullOrWhiteSpace(TermsOfUse) || !string.IsNullOrWhiteSpace(PrivacyPolicy);
    /// <summary>
    /// 给界面显示的类型名。工具、运行时、扩展在用户眼里是一回事，都归"扩展功能"，
    /// 别再拆出一堆没人看得懂的分类。
    /// </summary>
    public string KindText => Kind switch
    {
        "wallpaper" => "壁纸源",
        "work" => "作品源",
        "lyrics" => "歌词源",
        "theme" => "样式包",
        _ => "扩展功能"
    };

    /// <summary>工具和运行时都不是插件 DLL：装到独立目录、不参与加载。</summary>
    public bool IsTool => Kind is "tool" or "runtime";

    /// <summary>
    /// 工具 / 运行时落到哪个目录。installTo 是相对数据根的子路径，
    /// 不写就按 id 建一个目录，省得清单里每条都重复。
    /// </summary>
    public string ToolDirectory => Path.Combine(AppPaths.Root, AppPaths.SanitizeName(InstallTo ?? Id, Id));

    /// <summary>有下载地址才能装；只给了主页的只能去主页看。</summary>
    public bool CanDownload => !string.IsNullOrWhiteSpace(DownloadUrl);

    /// <summary>插件 DLL 的文件名。本地加载时按这个名字去仓库登记里对 MD5。</summary>
    public bool HasFile => !string.IsNullOrWhiteSpace(File) && !string.IsNullOrWhiteSpace(FileMd5);
}

/// <summary>插件清单从哪儿拉。国内直连 GitHub 经常不通，让用户自己挑一条能走的路。</summary>
public enum PluginMirror
{
    /// <summary>GitHub 原始地址。</summary>
    GitHub,

    /// <summary>jsDelivr 公共 CDN。快，但 @main 有较长的缓存。</summary>
    JsDelivr,

    /// <summary>gh-proxy 反向代理。不缓存，改完清单基本立刻可见。</summary>
    GhProxy
}

/// <summary>插件附带的一个依赖文件。和插件本体一样要登记 MD5，否则照样拒绝加载。</summary>
public sealed record PluginDependency(string File, string Md5);

/// <summary>读插件仓库失败。消息直接显示给用户，要带上具体的 HTTP 状态码。</summary>
public sealed class PluginFeedException(string message) : Exception(message);

/// <summary>
/// 从 GitHub 仓库拉插件清单。
///
/// 只读一个 JSON，不下载、不加载任何可执行文件 —— 插件装不装、怎么装是用户和插件作者的事，
/// 客户端不承担加载别人代码的风险。清单地址写死在这里，换仓库改这一行。
/// </summary>
public sealed class PluginCatalog
{
    private const string Repository = "Gorden-86/DimensionalRadio-Plugins";
    private const string IndexPath = "plugins.json";
    private const string Branch = "main";

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly PluginMirror _mirror;

    public PluginCatalog(PluginMirror mirror) => _mirror = mirror;

    /// <summary>按选定的镜像拼清单地址。</summary>
    public static string BuildUrl(PluginMirror mirror) => mirror switch
    {
        PluginMirror.JsDelivr => $"https://cdn.jsdelivr.net/gh/{Repository}@{Branch}/{IndexPath}",
        PluginMirror.GhProxy => $"https://gh-proxy.com/https://raw.githubusercontent.com/{Repository}/{Branch}/{IndexPath}",
        _ => $"https://raw.githubusercontent.com/{Repository}/{Branch}/{IndexPath}"
    };

    public async Task<IReadOnlyList<PluginEntry>> FetchAsync(CancellationToken cancellationToken = default)
    {
        var indexUrl = BuildUrl(_mirror);

        HttpResponseMessage response;
        try
        {
            response = await Http.GetAsync(indexUrl, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PluginFeedException("连接插件仓库超时");
        }
        catch (HttpRequestException exception)
        {
            throw new PluginFeedException($"连不上插件仓库：{exception.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // 用户点名要看具体的 HTTP 状态，不要含糊成"加载失败"。
                var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? string.Empty : $" {response.ReasonPhrase}";
                throw new PluginFeedException($"HTTP {(int)response.StatusCode}{reason}");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);

            PluginIndex? index;
            try
            {
                index = JsonSerializer.Deserialize<PluginIndex>(json, JsonOptions);
            }
            catch (JsonException)
            {
                throw new PluginFeedException("插件清单不是有效的 JSON");
            }

            return index?.Plugins ?? [];
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/0.2");
        return client;
    }

    private sealed class PluginIndex
    {
        [JsonPropertyName("plugins")] public List<PluginEntry>? Plugins { get; set; }
    }
}
