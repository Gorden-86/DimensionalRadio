using DimensionalRadio.Plugins;
using Lyricify.Lyrics.Decrypter.Krc;
using Lyricify.Lyrics.Parsers;
using Lyricify.Lyrics.Searchers;
using KugouApi = Lyricify.Lyrics.Providers.Web.Kugou.Api;
using LrclibApi = Lyricify.Lyrics.Providers.Web.LRCLIB.Api;
using NeteaseApi = Lyricify.Lyrics.Providers.Web.Netease.Api;
using QQMusicApi = Lyricify.Lyrics.Providers.Web.QQMusic.Api;

namespace DimensionalRadio.Plugins.Lyrics;

internal enum Source
{
    AppleTtml,
    Netease,
    QQMusic,
    Kugou,
    Lrclib
}

/// <summary>
/// 一个源找下来的结果：命中的词，和那首歌的匹配分。
/// 没拿到词的也把分数带上，几个源并列跑坏掉时看日志方便。
/// </summary>
internal readonly record struct SourceHit(Source Source, LyricDocument? Document, int Score);

/// <summary>
/// 五个在线源各一条取词路径：搜候选 → 挑最像的 → 取词 → 交给 LyricParser 归一。
///
/// 各站给的东西不一样：Apple 逐字是官方 TTML，网易云是 LRC 或逐字 YRC，QQ 是 QRC，
/// 酷狗是加密的 KRC，LRCLIB 是标准 LRC。差异都收在这几个方法里，
/// 上层只管把开着的源一起发出去、按分数挑。
/// </summary>
internal static class LyricsSources
{
    /// <summary>日志出口，Initialize 时由 LyricsPlugin 接上。</summary>
    internal static Action<string>? Log;

    // QQ 匿名搜索的配额很紧：高频请求会触发软降权（code=0 但列表恒空，2026-12-02 排查实证），
    // 越打越死，权重要过一阵才自己恢复。所以 QQ 每首歌只发一条主查询，连续几首空手就冷却
    // 几分钟不再打；其它源没有这个限制。
    private static int _qqEmptyStreak;
    private static DateTimeOffset _qqCoolUntil;
    private const int QQMaxEmptyStreak = 3;
    private const int QQCoolSeconds = 180;
    public static string DisplayName(Source source) => source switch
    {
        Source.AppleTtml => AppleTtmlSource.DisplayName(),
        Source.Netease => "网易云",
        Source.QQMusic => "QQ 音乐",
        Source.Kugou => "酷狗",
        _ => "LRCLIB"
    };

    public static Task<SourceHit> FindAsync(Source source, LyricRequest request, CleaningOptions options,
        bool qqRateLimit, CancellationToken token) =>
        source switch
        {
            Source.AppleTtml => AppleTtmlSource.FindAsync(request, options, token),
            Source.Netease => FindNeteaseAsync(request, options, token),
            Source.QQMusic => FindQQMusicAsync(request, options, qqRateLimit, token),
            Source.Kugou => FindKugouAsync(request, options, token),
            _ => FindLrclibAsync(request, options, token)
        };

    /// <summary>网易云：内存已有真实 songId 时直拉歌词接口跳过搜索，否则按歌名搜索匹配；有逐字 YRC 优先逐字。</summary>
    private static async Task<SourceHit> FindNeteaseAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        string id;
        int score;

        if (!string.IsNullOrWhiteSpace(request.NetEaseSongId))
        {
            id = request.NetEaseSongId.Trim();
            score = 1000;
            Log?.Invoke($"网易云源：命中内存 songId={id}，直接拉取歌词");
        }
        else
        {
            var candidates = await SearchAsync(Searchers.Netease, request, token);
            var (best, matchScore) = LyricsMatcher.PickBest(request, candidates);

            if (best is not NeteaseSearchResult { Id: var matchedId } || string.IsNullOrEmpty(matchedId))
            {
                return new SourceHit(Source.Netease, null, matchScore);
            }

            id = matchedId;
            score = matchScore;
        }

        var lyric = await new NeteaseApi().GetLyric(id);

        token.ThrowIfCancellationRequested();

        if (lyric is null || lyric.Nolyric) return new SourceHit(Source.Netease, null, score);

        var wordLevel = lyric.Yrc?.Lyric;
        var useWordLevel = !string.IsNullOrWhiteSpace(wordLevel);
        var main = useWordLevel ? wordLevel : lyric.Lrc?.Lyric;

        if (string.IsNullOrWhiteSpace(main)) return new SourceHit(Source.Netease, null, score);

        var data = useWordLevel ? YrcParser.Parse(main) : LrcParser.Parse(main);

        var document = LyricParser.Build(data, DisplayName(Source.Netease), request.DurationSeconds, options,
            LyricParser.TranslationMap(lyric.Tlyric?.Lyric),
            LyricParser.TranslationMap(lyric.Romalrc?.Lyric), useWordLevel ? null : main);

        return new SourceHit(Source.Netease, document, score);
    }

    /// <summary>QQ 音乐：默认带限流退避（可在开发者选项里开关），拿到候选后挑最像的，取 QRC 和译文。</summary>
    private static async Task<SourceHit> FindQQMusicAsync(LyricRequest request, CleaningOptions options,
        bool rateLimit, CancellationToken token)
    {
        if (rateLimit)
        {
            if (DateTimeOffset.Now < _qqCoolUntil)
            {
                Log?.Invoke($"QQ 音乐源限流冷却中（剩 {(_qqCoolUntil - DateTimeOffset.Now).TotalSeconds:0}s），跳过");
                return new SourceHit(Source.QQMusic, null, 0);
            }
        }
        else
        {
            _qqEmptyStreak = 0;
            _qqCoolUntil = default;
        }

        var candidates = await SearchAsync(Searchers.QQMusic, request, token, maxAttempts: rateLimit ? 1 : 3);
        var (best, score) = LyricsMatcher.PickBest(request, candidates);

        if (rateLimit)
        {
            if (best is null) CountQQEmpty();
            else _qqEmptyStreak = 0;
        }

        if (best is not QQMusicSearchResult qq) return new SourceHit(Source.QQMusic, null, score);

        var api = new QQMusicApi();
        var lyrics = await QqLyricsClient.FetchAsync(qq.Id, token);

        token.ThrowIfCancellationRequested();

        var main = lyrics?.Main;
        var translation = lyrics?.Trans;

        if (string.IsNullOrWhiteSpace(main))
        {
            var legacy = await api.GetLyric(qq.Mid);
            main = legacy?.Lyric;
            translation = legacy?.Trans;
        }

        if (string.IsNullOrWhiteSpace(main)) return new SourceHit(Source.QQMusic, null, score);

        var data = QrcParser.Parse(main);

        var document = LyricParser.Build(data, DisplayName(Source.QQMusic), request.DurationSeconds, options,
            LyricParser.TranslationMap(translation), lyrics?.Romanization);

        return new SourceHit(Source.QQMusic, document, score);
    }

    /// <summary>酷狗：先按曲目 hash 找歌词候选，挑时长最接近的，再下载解密成 KRC。</summary>
    private static async Task<SourceHit> FindKugouAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        var candidates = await SearchAsync(Searchers.Kugou, request, token);
        var (best, score) = LyricsMatcher.PickBest(request, candidates);

        if (best is not KugouSearchResult { Hash: var hash } || string.IsNullOrEmpty(hash))
        {
            return new SourceHit(Source.Kugou, null, score);
        }

        var duration = request.DurationSeconds is { } seconds ? (int)Math.Round(seconds) : (int?)null;
        var response = await new KugouApi().GetSearchLyrics(Query(request), duration, hash);

        token.ThrowIfCancellationRequested();

        // 这两个字段按 HTTP 习惯回 200，别只认 0。
        if (response is not { Status: 200 } || response.Candidates is not { Count: > 0 } all)
            return new SourceHit(Source.Kugou, null, score);

        var usable = all
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Id) && !string.IsNullOrWhiteSpace(candidate.AccessKey))
            .OrderBy(candidate => duration is { } target ? Math.Abs(candidate.Duration - target) : 0)
            .FirstOrDefault();

        if (usable is null) return new SourceHit(Source.Kugou, null, score);

        var krc = await Helper.GetLyricsAsync(usable.Id, usable.AccessKey);

        token.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(krc)) return new SourceHit(Source.Kugou, null, score);

        var data = KrcParser.Parse(krc);

        // 译文 KrcParser 自己已经贴进行里了（type 1），罗马音在 type 0，得单独挖。
        var document = LyricParser.Build(data, DisplayName(Source.Kugou), request.DurationSeconds, options,
            romanizations: LyricParser.TranslationMap(KugouRomanization.Extract(krc)));

        return new SourceHit(Source.Kugou, document, score);
    }

    /// <summary>
    /// LRCLIB：按曲名、歌手、时长一次查回候选，只有带时间轴的 lrc 能用，纯文本对不上进度。
    /// 搜索词走按来源分流后的清洗值；LRCLIB 按标题精确检索，括号多一个就一条都搜不到，
    /// QQ 来源剥完别名括号后仍没结果时用原词再兜底一次。
    /// </summary>
    private static async Task<SourceHit> FindLrclibAsync(LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        var title = LyricsSourcePolicy.CleanTitle(request);
        var artist = string.Join(" ", LyricCleaning.SplitArtists(request.Artist)
            .Select(value => LyricsSourcePolicy.CleanArtistName(value, request)));

        var items = await new LrclibApi().Search(title, artist, request.Album, request.DurationSeconds);

        if ((items is null || items.Count == 0) && LyricsSourcePolicy.IsQQMusic(request.PlaybackSourceId))
        {
            items = await new LrclibApi().Search(request.Title, request.Artist, request.Album, request.DurationSeconds);
        }

        token.ThrowIfCancellationRequested();

        if (items is not { Count: > 0 }) return new SourceHit(Source.Lrclib, null, 0);

        var best = items
            .Select(item => (Item: item, Score: LyricsMatcher.Score(request, item.TrackName,
                [item.ArtistName], item.AlbumName, item.Duration)))
            .Where(scored => scored.Score >= LyricsMatcher.MinimumScore && !scored.Item.Instrumental
                && !string.IsNullOrWhiteSpace(scored.Item.SyncedLyrics))
            .OrderByDescending(scored => scored.Score)
            .FirstOrDefault();

        if (best.Item?.SyncedLyrics is not { } synced) return new SourceHit(Source.Lrclib, null, best.Score);

        var data = LrcParser.Parse(synced);

        var document = LyricParser.Build(data, DisplayName(Source.Lrclib), request.DurationSeconds, options,
            enhancedLrc: synced);

        return new SourceHit(Source.Lrclib, document, best.Score);
    }

    /// <summary>
    /// 搜候选：按清洗后的搜索词挨个试。QQ 走 maxAttempts=1（配额紧），其它源最多三次 ——
    /// 全试一遍要等好几轮网络，歌名去掉译名后大多数一次就中。
    /// </summary>
    private static async Task<List<ISearchResult>?> SearchAsync(Searchers source, LyricRequest request,
        CancellationToken token, int maxAttempts = 3)
    {
        var searcher = source.GetSearcher();
        List<ISearchResult>? results = null;
        var attempts = 0;

        foreach (var query in LyricCleaning.SearchQueries(request))
        {
            if (attempts++ >= maxAttempts) break;

            results = await searcher.SearchForResults(query);

            token.ThrowIfCancellationRequested();

            if (results is { Count: > 0 }) break;
        }

        return results;
    }

    private static string Query(LyricRequest request) =>
        string.IsNullOrWhiteSpace(request.Artist) ? request.Title : $"{request.Title} {request.Artist}";

    /// <summary>QQ 连续空手计数：到阈值就进入冷却，把请求量压到限流阈值以下。</summary>
    private static void CountQQEmpty()
    {
        if (++_qqEmptyStreak < QQMaxEmptyStreak) return;

        _qqCoolUntil = DateTimeOffset.Now.AddSeconds(QQCoolSeconds);
        _qqEmptyStreak = 0;
        Log?.Invoke($"QQ 音乐源连续 {QQMaxEmptyStreak} 首空手，疑似限流，冷却 {QQCoolSeconds}s");
    }
}
