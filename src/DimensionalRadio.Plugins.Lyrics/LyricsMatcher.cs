using System.Text;
using System.Text.RegularExpressions;
using DimensionalRadio.Plugins;
using Lyricify.Lyrics.Searchers;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// 候选曲目的匹配分。曲名和歌手各占四成，专辑和时长各占一成 ——
/// 平台的时长常和本地播放器有点差，不能让几秒的差距把对的歌刷掉。
/// </summary>
internal static partial class LyricsMatcher
{
    /// <summary>低于这个分就不认，宁可没词也不贴一首别人的歌。</summary>
    public const int MinimumScore = 60;

    /// <summary>切歌时 TV Size / Short / 伴奏 等版本标记必须与请求一致，避免完整版被误配成 TV 版或伴奏。</summary>
    [GeneratedRegex(@"\b(tv[\s._-]*(size|ver(sion)?|edit)|short[\s._-]*(ver(sion)?|edit)|movie[\s._-]*edit|game[\s._-]*size)\b|TV\s*版", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortVersionTag();

    [GeneratedRegex(@"\b(off[\s._-]*vocal|instrumental|inst\.?|karaoke)\b|伴奏|纯音乐", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentalTag();

    private const double TitleWeight = 0.40;
    private const double ArtistWeight = 0.40;
    private const double AlbumWeight = 0.10;
    private const double DurationWeight = 0.10;

    /// <summary>
    /// 从搜索结果里挑最像的一条，连分数一起给出来。
    /// 几个源并列搜的时候，靠这个分数在源之间比高低。
    /// </summary>
    public static (ISearchResult? Result, int Score) PickBest(LyricRequest request, List<ISearchResult>? candidates)
    {
        if (candidates is not { Count: > 0 }) return (null, 0);

        ISearchResult? best = null;
        var bestScore = 0;

        foreach (var candidate in candidates)
        {
            var score = Score(request, candidate.Title, candidate.Artists, candidate.Album,
                candidate.DurationMs is { } ms ? ms / 1000.0 : null);

            if (best is null || score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return bestScore >= MinimumScore ? (best, bestScore) : (null, bestScore);
    }

    public static int Score(LyricRequest request, string? title, IEnumerable<string>? artists, string? album,
        double? durationSeconds)
    {
        var titleScore = Similarity(request.Title, title);
        var artistScore = BestArtist(request.Artist, artists);
        var albumScore = Similarity(request.Album, album);
        var durationScore = DurationSimilarity(request.DurationSeconds, durationSeconds);

        var total = TitleWeight * titleScore + ArtistWeight * artistScore
            + AlbumWeight * albumScore + DurationWeight * durationScore;

        // 1. 版本词互斥：请求不是 TV/Short 版而候选是（或反过来），重罚 35 分；伴奏同理。
        var penalty = 0.0;
        var reqTitle = request.Title ?? string.Empty;
        var candTitle = title ?? string.Empty;
        if (ShortVersionTag().IsMatch(reqTitle) != ShortVersionTag().IsMatch(candTitle))
            penalty += 0.35;
        if (InstrumentalTag().IsMatch(reqTitle) != InstrumentalTag().IsMatch(candTitle))
            penalty += 0.40;

        // 2. 大时长偏差惩罚：排除 60s 左右的试听片段后，相差超 60 秒大概率不是同一版本，扣 30 分。
        if (request.DurationSeconds is > 70 && durationSeconds is > 0)
        {
            var diff = Math.Abs(request.DurationSeconds.Value - durationSeconds.Value);
            if (diff > 60) penalty += 0.30;
        }

        return Math.Max(0, (int)Math.Round((total - penalty) * 100));
    }

    /// <summary>请求里的歌手可能写了"周杰伦、方文山"，逐个跟候选的每位歌手比，取最高。</summary>
    private static double BestArtist(string? requested, IEnumerable<string>? candidates)
    {
        var wanted = SplitArtists(requested);
        var offered = SplitArtists(candidates);

        var best = 0.0;

        foreach (var one in wanted)
        {
            foreach (var other in offered)
            {
                best = Math.Max(best, Similarity(one, other));
            }
        }

        return best;
    }

    /// <summary>
    /// 请求里的歌手可能写了"周杰伦、方文山"，逐个跟候选的每位歌手比，取最高。
    /// 拆完分隔符再把括号注音拆成独立候选：「Walküre (ワルキューレ)」拆出 Walküre 和 ワルキューレ ——
    /// 站内只写假名（网易云）或只写拉丁名（QQ）的候选都能对上；Jaro 的窗口匹配
    /// 对括号后缀的错位零容忍，整串比过去就是 0。
    /// </summary>
    private static IEnumerable<string> SplitArtists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;

        foreach (var piece in value.Split([',', '，', '、', '/', '&', '＆'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return piece;

            var matches = BracketContent().Matches(piece);

            if (matches.Count == 0) continue;

            foreach (Match match in matches)
            {
                var inner = match.Groups[1].Value.Trim();

                if (inner.Length > 0) yield return inner;
            }

            var bare = string.Join(' ', BracketContent().Replace(piece, " ")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            if (bare.Length > 0) yield return bare;
        }
    }

    private static IEnumerable<string> SplitArtists(IEnumerable<string>? values) =>
        values is null ? [] : values.SelectMany(SplitArtists);

    [GeneratedRegex(@"[（(]([^（）()]+)[)）]")]
    private static partial Regex BracketContent();

    /// <summary>差 1 秒以内算完全一致，差到 10 秒就完全不算。</summary>
    private static double DurationSimilarity(double? requested, double? offered)
    {
        if (requested is not > 0 || offered is not > 0) return 0;

        var difference = Math.Abs(requested.Value - offered.Value);

        if (difference <= 1) return 1;
        if (difference >= 10) return 0;

        return 1 - (difference - 1) / 9;
    }

    private static double Similarity(string? left, string? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);

        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;

        return JaroWinkler(a, b);
    }

    /// <summary>
    /// 归一化先剥译名括号：网易云曲名「いけないボーダーライン」不带译名，播放器标题带
    /// 「 (禁绝边境线)」，不剥的话相似度被译名拖到门槛下。括号里是版本词
    /// （Live/伴奏这类）就不剥 —— 版本信息还要留着分辨同名曲。
    /// </summary>
    private static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : LyricCleaning.WithoutTranslation(value).Normalize(NormalizationForm.FormKC).ToLowerInvariant().Trim();

    private static double JaroWinkler(string a, string b)
    {
        var jaro = Jaro(a, b);

        if (jaro < 0.7) return jaro;

        var prefix = 0;
        var limit = Math.Min(4, Math.Min(a.Length, b.Length));

        while (prefix < limit && a[prefix] == b[prefix]) prefix++;

        return jaro + prefix * 0.1 * (1 - jaro);
    }

    private static double Jaro(string a, string b)
    {
        var window = Math.Max(0, Math.Max(a.Length, b.Length) / 2 - 1);

        var aMatched = new bool[a.Length];
        var bMatched = new bool[b.Length];
        var matches = 0;

        for (var i = 0; i < a.Length; i++)
        {
            var start = Math.Max(0, i - window);
            var end = Math.Min(i + window + 1, b.Length);

            for (var j = start; j < end; j++)
            {
                if (bMatched[j] || a[i] != b[j]) continue;

                aMatched[i] = true;
                bMatched[j] = true;
                matches++;
                break;
            }
        }

        if (matches == 0) return 0;

        var transpositions = 0;
        var cursor = 0;

        for (var i = 0; i < a.Length; i++)
        {
            if (!aMatched[i]) continue;

            while (!bMatched[cursor]) cursor++;

            if (a[i] != b[cursor]) transpositions++;
            cursor++;
        }

        return (matches / (double)a.Length + matches / (double)b.Length
            + (matches - transpositions / 2.0) / matches) / 3;
    }
}
