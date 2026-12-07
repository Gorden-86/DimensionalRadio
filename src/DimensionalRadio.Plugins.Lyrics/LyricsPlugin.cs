using System.Globalization;
using System.Reflection;
using DimensionalRadio.Plugins;

[assembly: AssemblyMetadata("PluginFooter",
    "免责声明：本插件仅响应当前播放曲目在线检索歌词并用于本地实时展示，不提供音视频下载或再分发。\n歌词数据来源于对应第三方平台及公共歌词库（如 LRCLIB），版权归原权利人所有，仅限个人学习与桌面欣赏使用。")]

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// 在线歌词插件：收到换歌广播就去各个源找词，按匹配度挑最像的一份交给宿主。
///
/// 设置项都声明在这里，宿主照着画界面 —— 加源、加清洗开关只动这个文件，不用碰主程序。
/// 所有源都拿不到就什么都不交，界面显示什么由宿主决定。
/// </summary>
public sealed class LyricsPlugin : ILyricsPlugin, IOpenSourcePlugin, ILegalNoticePlugin
{
    /// <summary>插件独有引入的第三方开源库（与主程序共用的运行时库不再重复声明）。</summary>
    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("Lyricify.Lyrics.Helper", "0.2.1", "Apache-2.0",
            "https://github.com/WXRIW/Lyricify-Lyrics-Helper", "网易云 / QQ 音乐 / 酷狗的歌词搜索、解析与 KRC 解密")
    ];

    public string PrivacyPolicy =>
        """
        - **网络请求**：切歌时将正在播放曲目的歌名、歌手、专辑名与时长发送到你在设置中启用的公开歌词接口（Apple 曲库 / lrc.red、网易云音乐、QQ 音乐、酷狗音乐、LRCLIB）以检索歌词。
        - **数据范围**：请求仅包含曲目元数据，不携带你的个人身份信息；对应请求受各第三方服务商的隐私政策约束。
        """;

    public string TermsOfUse =>
        """
        - 本插件仅按当前播放曲目在线检索歌词用于本地实时展示，不提供音视频下载或再分发。
        - 歌词内容来源于对应第三方平台及公共歌词库，版权归原权利人所有，仅供个人学习与桌面欣赏使用。
        """;
    /// <summary>
    /// 几个源一起发出去之后最多等这么久。
    /// 桌面歌词跟着歌走，不能为一首词干等；窗口内回来的都算候选，晚到的就不带了。
    /// </summary>
    private static readonly TimeSpan CollectionWindow = TimeSpan.FromSeconds(5);

    /// <summary>曲目缓存放几首、放多久。A 切 B 切回 A 时直接交上次的词，别再打一轮接口。</summary>
    private const int CacheTracks = 8;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private long _cacheTick;

    private IPluginContext? _context;



    public string Id => "lyrics";

    public string Name => "在线歌词";

    public string Description => "按歌名和歌手找歌词，支持 Apple 逐字、网易云、QQ 音乐、酷狗和 LRCLIB。";

    public string Version => typeof(LyricsPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("source.apple", "Apple 逐字", "", PluginSettingType.Flag, "1", Group: "歌词源"),
        new("source.netease", "网易云", "", PluginSettingType.Flag, "1", Group: "歌词源"),
        new("source.qq", "QQ 音乐", "", PluginSettingType.Flag, "1", Group: "歌词源"),
        new("source.kugou", "酷狗", "", PluginSettingType.Flag, "1", Group: "歌词源"),
        new("source.lrclib", "LRCLIB", "", PluginSettingType.Flag, "1", Group: "歌词源"),
        new("simplified", "繁体转简体", "", PluginSettingType.Flag, "1", Group: "歌词清洗"),
        new("infoLines", "过滤制作信息", "过滤作词/作曲等署名行", PluginSettingType.Flag, "1", Group: "歌词清洗"),
        new("furigana", "隐藏假名注音", "", PluginSettingType.Flag, "1", Group: "歌词清洗"),
        new("placeholder", "隐藏无词提示", "过滤「纯音乐」「暂无歌词」占位行", PluginSettingType.Flag, "1", Group: "歌词清洗"),
        new("desktop", "桌面显示歌词", "", PluginSettingType.Flag, "0", Group: "桌面歌词"),
        new("desktop.translation", "显示翻译", "", PluginSettingType.Flag, "1", Group: "桌面歌词"),
        new("desktop.romanization", "显示罗马音", "", PluginSettingType.Flag, "1", Group: "桌面歌词"),
        new("desktop.scan", "逐字扫描", "", PluginSettingType.Flag, "1", Group: "桌面歌词"),
        new("desktop.autoInverse", "自动反色", "按背景亮度切换深浅字色", PluginSettingType.Flag, "1", Group: "桌面歌词"),
        new("debug", "桌面歌词调试", "换词时将飞字坐标与位差写入日志",
            PluginSettingType.Flag, "0", Category: PluginSettingCategory.Developer),
        new("qq.rateLimit", "QQ 音乐限流", "开启时每首仅查 1 次，连续 3 首空手冷却 180 秒；关闭后放开重试且不冷却",
            PluginSettingType.Flag, "1", Category: PluginSettingCategory.Developer)
    ];

    public void Initialize(IPluginContext context)
    {
        _context = context;
        LyricsSources.Log = message => context.Log(message);
        _context.Log("歌词插件已就绪");
    }

    public async Task<bool> OnTrackChangedAsync(LyricRequest request, ILyricsSink sink,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Title)) return false;

        // 浏览器和视频 App 的 SMTC 标题是视频标题不是歌名，搜出来也必然对不上进度，直接不搜。
        if (!LyricsSourcePolicy.ShouldFetch(request.PlaybackSourceId))
        {
            _context?.Log($"来源「{request.PlaybackSourceId}」按视频/浏览器处理，跳过取词");
            return false;
        }

        var options = Options();
        var sources = Enabled();

        if (sources.Count == 0)
        {
            _context?.Log("歌词源全关着，没有可查的地方");
            return false;
        }

        var cacheKey = CacheKey(request, options, sources);

        // A 切 B 切回 A 时上次的词还在，先交缓存，省一轮接口——QQ、Apple 的配额都经不起反复切。
        if (Replay(cacheKey, request.Title, sink, cancellationToken)) return true;

        // 开着的源一起发出去，边完成边收；收满一个窗口就走，剩下的当没赶上。
        // 拿到后按匹配分取最像的一份，不是谁先回来用谁。
        var tasks = sources.Select(source => ProbeAsync(source, request, options, cancellationToken)).ToList();
        var hits = new List<SourceHit>(sources.Count);

        using var window = new CancellationTokenSource(CollectionWindow);

        try
        {
            await foreach (var done in Task.WhenEach(tasks).WithCancellation(window.Token))
            {
                hits.Add(await done);
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口到点，手上这些就是全部候选。
        }

        // 只有外面主动叫停才算取消；窗口超时不算。
        cancellationToken.ThrowIfCancellationRequested();

        var found = hits.Where(hit => hit.Document is { Lines.Count: > 0 }).OrderByDescending(hit => hit.Score).ToList();

        if (found.Count == 0) return false;

        Remember(cacheKey, found);

        // 每个源的词都交上去，来源标在 Source 上，宿主按来源收着给用户右键挑。
        // 按匹配分从高到低逐份提：宿主"自动"是先到先用，最高分的那份先到先上屏，
        // 和以前只交一份的行为一致；其余的只入菜单不上屏。
        Submit(found, sink, request.Title);

        return true;
    }

    /// <summary>
    /// 命中就按原顺序把上次的候选再交一遍；过期、没命中都返回 false 去走真取词。
    /// 文档已经按当时的清洗选项处理过，key 里带了选项，所以不会把旧规则的字端上来。
    /// </summary>
    private bool Replay(string key, string title, ILyricsSink sink, CancellationToken token)
    {
        List<SourceHit>? hits = null;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var entry))
            {
                if (DateTimeOffset.Now - entry.At <= CacheLifetime)
                {
                    entry.Used = ++_cacheTick;
                    hits = entry.Hits;
                }
                else
                {
                    _cache.Remove(key);
                }
            }
        }

        if (hits is null) return false;

        token.ThrowIfCancellationRequested();

        _context?.Log($"曲目缓存命中：「{title}」，交回 {hits.Count} 份候选");
        Submit(hits, sink, null);
        return true;
    }

    private void Remember(string key, List<SourceHit> hits)
    {
        lock (_cacheLock)
        {
            var now = DateTimeOffset.Now;

            _cache[key] = new CacheEntry { At = now, Used = ++_cacheTick, Hits = hits };

            // 顺手清过期，再按最近使用踢掉多出来的；缓存只活在这次运行里，不落盘。
            foreach (var expired in _cache.Where(pair => now - pair.Value.At > CacheLifetime).Select(pair => pair.Key).ToArray())
                _cache.Remove(expired);

            while (_cache.Count > CacheTracks)
                _cache.Remove(_cache.OrderBy(pair => pair.Value.Used).First().Key);
        }
    }

    private void Submit(IEnumerable<SourceHit> hits, ILyricsSink sink, string? title)
    {
        foreach (var hit in hits)
        {
            if (hit.Document is not { Lines.Count: > 0 } document) continue;

            if (title is not null)
                _context?.Log($"歌词候选：{document.Source}「{title}」（{hit.Score} 分）");

            sink.Submit(document);
        }
    }

    /// <summary>缓存键：曲目身份 + 开着的源 + 清洗选项。同一首歌换播放器、来源名不同都不影响。</summary>
    private static string CacheKey(LyricRequest request, CleaningOptions options, List<Source> sources)
    {
        var title = (request.CanonicalTitle ?? request.Title).Trim().ToLowerInvariant();
        var artist = (request.CanonicalArtist ?? request.Artist).Trim().ToLowerInvariant();
        var duration = request.DurationSeconds is { } seconds
            ? Math.Round(seconds, 1).ToString("0.0", CultureInfo.InvariantCulture)
            : "-";

        var neteaseId = request.NetEaseSongId?.Trim() ?? string.Empty;
        return string.Join('\u0001', title, artist, duration, neteaseId, string.Join(',', sources),
            $"{(options.FilterInfoLines ? 1 : 0)}{(options.HideFurigana ? 1 : 0)}{(options.ToSimplified ? 1 : 0)}{(options.HidePlaceholders ? 1 : 0)}");
    }

    private sealed class CacheEntry
    {
        public required DateTimeOffset At { get; init; }
        public required List<SourceHit> Hits { get; init; }
        public long Used { get; set; }
    }

    /// <summary>一个源单独跑。挂了、超时了都只当它没找到，不能让别的源跟着一起完蛋。</summary>
    private async Task<SourceHit> ProbeAsync(Source source, LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        try
        {
            return await LyricsSources.FindAsync(source, request, options, On("qq.rateLimit"), token);
        }
        catch (OperationCanceledException)
        {
            return new SourceHit(source, null, 0);
        }
        catch (Exception exception)
        {
            _context?.Log($"{LyricsSources.DisplayName(source)} 取词失败：{exception.Message}");
            return new SourceHit(source, null, 0);
        }
    }

    /// <summary>把设置页的开关读成清洗参数。没配过就当默认开着。</summary>
    private CleaningOptions Options() => new(
        FilterInfoLines: _context?.GetSetting("infoLines") != "0",
        HideFurigana: _context?.GetSetting("furigana") != "0",
        ToSimplified: _context?.GetSetting("simplified") == "1",
        HidePlaceholders: _context?.GetSetting("placeholder") != "0");

    /// <summary>设置里开着的源，关掉的不查。</summary>
    private List<Source> Enabled()
    {
        var sources = new List<Source>(5);

        if (On("source.apple")) sources.Add(Source.AppleTtml);
        if (On("source.netease")) sources.Add(Source.Netease);
        if (On("source.qq")) sources.Add(Source.QQMusic);
        if (On("source.kugou")) sources.Add(Source.Kugou);
        if (On("source.lrclib")) sources.Add(Source.Lrclib);

        return sources;
    }

    private bool On(string key) => _context?.GetSetting(key) is not ("0" or "false" or "False");
}
