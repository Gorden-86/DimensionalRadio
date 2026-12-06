using System.Globalization;
using System.Reflection;
using DimensionalRadio.Plugins;

[assembly: AssemblyMetadata("PluginFooter",
    "免责声明：本插件仅作为第三方客户端辅助工具，仅响应用户主动发起的搜索与本地缓存操作，所有登录凭据与缓存内容均仅保存于用户本地设备。\n请遵守相关平台服务协议及著作权法律法规，仅限个人学习与桌面美化使用，因使用本插件产生的相关责任由使用者自行承担。")]

namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>
/// B 站视频源插件。
///
/// 干三件事：按关键词搜视频、列分P、把某一P 下成本地 mp4。
/// 选片面板要的预览地址也由它给 —— 预览直接播网络流，不落盘。
/// 建场景、切壁纸都是宿主的事，插件不碰壁纸后端，也不碰数据库。
/// </summary>
public sealed class BilibiliPlugin : IVideoPanelPlugin, ILoginPlugin, IOpenSourcePlugin, ILegalNoticePlugin
{
    /// <summary>插件引入的第三方开源库。SDK 包和系统运行时不用声明。</summary>
    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("QRCoder", "1.6.0", "MIT",
            "https://github.com/codebude/QRCoder/", "扫码登录的二维码生成")
    ];

    public string PrivacyPolicy =>
        """
        - **网络请求**：响应你主动发起的操作访问哔哩哔哩接口（视频搜索、视频信息、分P与流地址获取、扫码登录轮询）。
        - **登录凭据**：扫码登录或手动填入的 Cookie 仅保存在本机，仅用于向哔哩哔哩请求你自己的数据，不会发送给任何其他服务器。
        - **本地缓存**：下载的视频仅保存在你指定的本地目录。对应网络请求受哔哩哔哩隐私政策约束。
        """;

    public string TermsOfUse =>
        """
        - 本插件为非官方第三方辅助工具，仅响应用户主动发起的搜索、预览与本地缓存操作。
        - 视频及相关内容版权归原作者及哔哩哔哩所有，仅供个人学习与本地桌面美化使用，请遵守哔哩哔哩用户协议及著作权相关法律法规。
        """;
    private readonly BilibiliLogin _login = new();

    private IPluginContext? _context;
    private BilibiliClient? _client;
    private string _clientCookie = string.Empty;



    public string Id => "bilibili";

    public string Name => "哔哩哔哩视频源";

    public string Description => "搜索 B 站视频，分P 逐个挑，能先预览再下载。不填凭据只能下 360P/480P。";

    public string Version => typeof(BilibiliPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("cookie", "登录凭据", "扫码自动写入，或粘贴含 SESSDATA 的 Cookie；未登录限 480P",
            PluginSettingType.Text, string.Empty),
        new("quality", "视频清晰度", "超出账号权限或视频上限时自动降档",
            PluginSettingType.Choice, "720P",
            ["360P", "480P", "720P", "1080P", "1080P+", "1080P60", "4K"])
    ];

    public Task<QrLoginSession> BeginLoginAsync(CancellationToken cancellationToken = default)
        => _login.BeginAsync(cancellationToken);

    public Task<QrLoginResult> PollLoginAsync(QrLoginSession session, CancellationToken cancellationToken = default)
        => _login.PollAsync(session, cancellationToken);

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _context.Log("B 站插件已就绪");
    }

    public async Task<IReadOnlyList<SourceVideo>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        var videos = await Client().SearchAsync(keyword, 1, cancellationToken);

        return videos
            .Select(video => new SourceVideo(video.Bvid, video.Title, video.Author, video.Cover, video.Duration))
            .ToArray();
    }

    public async Task<IReadOnlyList<SourcePart>> GetPartsAsync(SourceVideo video, CancellationToken cancellationToken = default)
        => await Client().GetPartsAsync(video.Id, cancellationToken);

    public async Task<string?> GetPreviewUrlAsync(SourceVideo video, SourcePart part, CancellationToken cancellationToken = default)
        => await Client().GetPreviewUrlAsync(video.Id, PartCid(part), cancellationToken);

    /// <summary>整条下载时只取第一 P，多 P 视频想全要就逐P 下。</summary>
    public async Task<DownloadedVideo> DownloadAsync(SourceVideo video, string targetDirectory,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var cid = await Client().GetFirstCidAsync(video.Id, cancellationToken);
        return await DownloadCidAsync(video, cid, targetDirectory, progress, cancellationToken);
    }

    public Task<DownloadedVideo> DownloadPartAsync(SourceVideo video, SourcePart part, string targetDirectory,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        => DownloadCidAsync(video, PartCid(part), targetDirectory, progress, cancellationToken);

    public bool CanRedownload(string localPath) => TryParseBiliFileName(localPath, out _, out _);

    /// <summary>从本地文件名（BVxxx-cid.mp4 或 BVxxx.mp4）反推视频源，按目标清晰度重新下载并替换原文件。</summary>
    public async Task<DownloadedVideo?> RedownloadQualityAsync(string localPath, string quality,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!TryParseBiliFileName(localPath, out var bvid, out var cid)) return null;

        var client = Client();
        var actualCid = cid ?? await client.GetFirstCidAsync(bvid, cancellationToken);
        var stream = await client.GetStreamAsync(bvid, actualCid, QualityCodeOf(quality), cancellationToken);

        var tempPath = $"{localPath}.redownload-{Guid.NewGuid():N}.tmp";
        try
        {
            await client.DownloadAsync(stream, tempPath, progress, cancellationToken);
            try
            {
                File.Move(tempPath, localPath, overwrite: true);
            }
            catch (IOException)
            {
                throw new PluginException("文件正被壁纸播放占用，请先暂停壁纸后重试");
            }

            _context?.Log($"已按 {stream.Quality} 重下替换：{Path.GetFileName(localPath)}");
            return new DownloadedVideo(localPath, stream.Quality);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static bool TryParseBiliFileName(string localPath, out string bvid, out long? cid)
    {
        bvid = string.Empty;
        cid = null;

        var name = Path.GetFileNameWithoutExtension(localPath);
        if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
            return false;

        var dash = name.IndexOf('-');
        if (dash < 0)
        {
            bvid = name;
            return bvid.Length >= 10;
        }

        bvid = name[..dash];
        var cidPart = name[(dash + 1)..];
        if (bvid.Length < 10 || !long.TryParse(cidPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCid))
            return false;

        cid = parsedCid;
        return true;
    }

    private async Task<DownloadedVideo> DownloadCidAsync(SourceVideo video, long cid, string targetDirectory,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var client = Client();
        var stream = await client.GetStreamAsync(video.Id, cid, QualityCode(), cancellationToken);

        // 文件名带 cid：同一视频的多个 P 各存各的，重复下同一 P 就覆盖缓存。
        var path = Path.Combine(targetDirectory, $"{video.Id}-{cid}.mp4");
        await client.DownloadAsync(stream, path, progress, cancellationToken);

        _context?.Log($"已下载「{video.Title}」（{stream.Quality}）");
        return new DownloadedVideo(path, stream.Quality);
    }

    private static long PartCid(SourcePart part) => long.Parse(part.Id, CultureInfo.InvariantCulture);

    /// <summary>把设置里的清晰度名字换成 B 站的 qn 值。</summary>
    private int QualityCode() => QualityCodeOf(_context?.GetSetting("quality") ?? "720P");

    private static int QualityCodeOf(string quality) => quality switch
    {
        "360P" => 16,
        "480P" => 32,
        "1080P" => 80,
        "1080P+" => 112,
        "1080P60" => 116,
        "4K" => 120,
        _ => 64
    };

    /// <summary>Cookie 改了要换客户端，不然还在用旧的登录态。</summary>
    private BilibiliClient Client()
    {
        var cookie = _context?.GetSetting("cookie") ?? string.Empty;

        if (_client is null || cookie != _clientCookie)
        {
            _client = new BilibiliClient(cookie);
            _clientCookie = cookie;
        }

        return _client;
    }
}
