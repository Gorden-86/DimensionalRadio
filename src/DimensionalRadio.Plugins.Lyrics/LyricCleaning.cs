using System.Text;
using System.Text.RegularExpressions;
using DimensionalRadio.Plugins;
using OpenccNetLib;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>哪些清洗开着。值都来自设置页，插件里不另存一份。</summary>
internal sealed record CleaningOptions(bool FilterInfoLines, bool HideFurigana, bool ToSimplified, bool HidePlaceholders);

/// <summary>
/// 从 AF Media Bar 那层维护出来的处理里挑出来的几样：搜索词清洗、占位行识别、
/// 翻译格式噪声清理、假名注音隐藏、简繁转换。
///
/// 都是纯字符串函数，不碰网络也不改时间轴，出问题能单独定位。
/// </summary>
internal static partial class LyricCleaning
{
    /// <summary>
    /// 搜索词序列，按播放来源分流清洗。
    /// 网易云拿到内存读的站内标准名时直接用干净值搜，原词放后面兜底；
    /// QQ 音乐的译名假名括号走宽规则剥别名；其余播放器沿用只剥尾部译名的旧规则。
    /// </summary>
    public static IReadOnlyList<string> SearchQueries(LyricRequest request)
    {
        List<string> queries;

        if (LyricsSourcePolicy.IsNetease(request.PlaybackSourceId) &&
            !string.IsNullOrWhiteSpace(request.CanonicalTitle))
        {
            // 站内标准名和搜索接口是同一套写法，干净值排前面，一次命中省掉后面两轮网络。
            var canonicalArtists = SplitArtists(request.CanonicalArtist);

            queries = [$"{request.CanonicalTitle} {request.CanonicalArtist}".Trim(), request.CanonicalTitle];
            queries.AddRange(canonicalArtists
                .Where(artist => artist.Length > 0)
                .Select(artist => $"{request.CanonicalTitle} {artist}".Trim()));

            queries.Add($"{request.Title} {request.Artist}".Trim());
        }
        else
        {
            var title = LyricsSourcePolicy.CleanTitle(request);
            var artists = SplitArtists(request.Artist);

            queries = [$"{title} {request.Artist}".Trim(), title, $"{request.Title} {request.Artist}".Trim()];
            foreach (var artist in artists)
            {
                queries.Add($"{title} {LyricsSourcePolicy.CleanArtistName(artist, request)}".Trim());
            }
        }

        var normalized = queries.Select(Normalize).Where(query => query.Length > 0);

        return queries.Concat(normalized)
            .Where(query => query.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>歌手字段可能用逗号、顿号、斜杠隔开，拆开逐个搜命中率更高。</summary>
    public static IReadOnlyList<string> SplitArtists(string? artist) =>
        string.IsNullOrWhiteSpace(artist)
            ? [string.Empty]
            : artist.Split([',', '，', '、', '/', '&', '＆'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// 全半角统一：半角中点 ･ 和全角 ・ 是同一个东西的两种写法，
    /// 不折叠的话「ふ･れ･ん･ど」搜不到「ふ・れ・ん・ど」。
    /// </summary>
    public static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : Whitespace().Replace(value.Normalize(NormalizationForm.FormKC), " ").Trim();

    /// <summary>平台用一行"暂无歌词"表示没词，这行不能当歌词显示。</summary>
    public static bool IsPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        var normalized = StripEdges(text);

        return Matches(normalized, NoLyricsMarkers)
            || Matches(normalized, InstrumentalMarkers)
            || Matches(normalized, TransientMarkers);
    }

    /// <summary>
    /// 网易云等源用双斜杠（// 、\\）占位表示"这行没有译文/罗马音"，
    /// trim 完全等价的才算 —— 别当成正文原样上屏。
    /// </summary>
    public static bool IsBlankPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        return StripEdges(text) is "//" or "\\\\";
    }

    /// <summary>
    /// 清掉整行的格式噪声：行首的「/ 」标记、整行包着的【】〖〗。
    /// 有些源的译文每行都糊一层这玩意，不清的话歌词看着像注释。
    /// </summary>
    public static string CleanMarkup(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var start = 0;
        var end = text.Length;

        while (true)
        {
            while (start < end && char.IsWhiteSpace(text[start])) start++;

            var leadingSlash = end - start > 1 && text[start] == '/' && char.IsWhiteSpace(text[start + 1]);

            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;

            if (leadingSlash)
            {
                start++;
                continue;
            }

            var bracketed = end - start >= 2
                && ((text[start] == '【' && text[end - 1] == '】') || (text[start] == '〖' && text[end - 1] == '〗'));

            if (!bracketed) break;

            start++;
            end--;
        }

        return text[start..end];
    }

    /// <summary>按设置清一整行：格式噪声、假名注音、简体化依次来。</summary>
    public static string CleanLine(string? text, CleaningOptions options, string? translation = null)
    {
        var clean = CleanMarkup(text);

        if (clean.Length == 0) return clean;

        if (options.HideFurigana && !TranslationCarriesBracket(clean, translation))
        {
            // 括号里只有假名基本是注音；译文也带括号内容时那是唱出来的人声，不能删。
            clean = KanaAnnotation().Replace(clean, string.Empty);
        }

        if (options.ToSimplified)
        {
            clean = Simplify(clean);
        }

        return clean.Trim();
    }

    /// <summary>逐字行也要同步删假名，否则主行和音节文本对不上。</summary>
    public static IReadOnlyList<LyricWord> CleanWords(IReadOnlyList<LyricWord> words, CleaningOptions options, string? translation = null)
    {
        if (words.Count == 0) return words;

        var text = string.Concat(words.Select(word => word.Text));
        var removed = Array.Empty<bool>();

        if (options.HideFurigana && !TranslationCarriesBracket(text, translation))
        {
            var matches = KanaAnnotation().Matches(text);
            if (matches.Count > 0)
            {
                removed = new bool[text.Length];
                foreach (Match match in matches) removed.AsSpan(match.Index, match.Length).Fill(true);
            }
        }

        var simplifyWords = options.ToSimplified && !ContainsKana(text);
        var result = new List<LyricWord>(words.Count);
        var offset = 0;

        foreach (var word in words)
        {
            var visible = new StringBuilder(word.Text.Length);

            for (var i = 0; i < word.Text.Length; i++)
            {
                if (removed.Length == 0 || !removed[offset + i]) visible.Append(word.Text[i]);
            }

            var cleaned = visible.ToString();
            var label = simplifyWords ? Simplify(cleaned) : cleaned;

            if (label.Length > 0) result.Add(new LyricWord(word.Start, word.End, label));

            offset += word.Text.Length;
        }

        return result;
    }

    /// <summary>日文歌词跟中文共用汉字，检测到假名或不含汉字（如英文、罗马音）时直接原样返回。</summary>
    public static string Simplify(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (ContainsKana(text) || !ContainsCjk(text)) return text;

        var converter = Converter();
        if (converter is null) return text;

        try
        {
            return converter.Convert(text);
        }
        catch
        {
            // 词典没装好时宁可给原文，也别把整首歌弄丢。
            return text;
        }
    }

    private static Opencc? _converter;
    private static readonly object ConverterLock = new();

    /// <summary>词典是懒加载的，第一次转会慢几百毫秒，之后就是查表。</summary>
    private static Opencc? Converter()
    {
        if (_converter is not null) return _converter;

        lock (ConverterLock)
        {
            try
            {
                _converter ??= new Opencc(OpenccConfig.T2S);
            }
            catch
            {
                return null;
            }
        }

        return _converter;
    }

    public static bool ContainsKana(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var c in text)
        {
            if ((c >= '\u3040' && c <= '\u309F') || (c >= '\u30A0' && c <= '\u30FF') || (c >= '\uFF66' && c <= '\uFF9F'))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var c in text)
        {
            if (c is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF' or >= '\uF900' and <= '\uFAFF')
                return true;
        }

        return false;
    }

    private static bool TranslationCarriesBracket(string text, string? translation)
    {
        if (string.IsNullOrEmpty(translation)) return false;

        foreach (Match match in TranslationBracket().Matches(translation))
        {
            var inner = match.Groups["inner"].Value;
            if (inner.Length == 0) continue;

            if (!KanaOnly().IsMatch(inner)) return true;
            if (text.Contains(inner, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>
    /// 剥掉标题尾部的译名括号。搜索词用它省掉译名干扰；打分归一化也用它，
    /// 站内曲名不带译名时两边才能对齐。括号里是版本词（Live/伴奏这类）就不剥。
    /// </summary>
    internal static string WithoutTranslation(string value)
    {
        var match = TranslationSuffix().Match(value);

        // 括号里是「Live」「伴奏」这类版本词，不是译名，不能去。
        return match.Success && !VersionSuffix().IsMatch(match.Value) ? value[..match.Index].Trim() : value.Trim();
    }

    private static string StripEdges(string text) => text
        .Trim()
        .Trim('（', '）', '(', ')', '[', ']', '【', '】', '《', '》', '，', ',', '。', '.', '、', '~', '～', '-', '—', ':', '：', ';', '；')
        .Replace(" ", string.Empty, StringComparison.Ordinal)
        .Replace("\u3000", string.Empty, StringComparison.Ordinal)
        .Replace("\t", string.Empty, StringComparison.Ordinal)
        .Trim();

    /// <summary>整行就是一个标记，或者很短的行里带着标记，才算占位；真歌词不会短到只剩一句"暂无歌词"。</summary>
    private static bool Matches(string normalized, IReadOnlyList<string> markers)
    {
        if (normalized.Length == 0) return true;

        foreach (var marker in markers)
        {
            if (normalized.Equals(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        if (normalized.Length > 24) return false;

        foreach (var marker in markers)
        {
            if (normalized.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static readonly string[] NoLyricsMarkers =
    [
        "暂无歌词", "暫無歌詞", "该歌曲暂无歌词", "該歌曲暫無歌詞", "此歌曲暂无歌词",
        "no lyrics", "lyrics not available", "lyrics unavailable"
    ];

    private static readonly string[] InstrumentalMarkers =
    [
        "純音樂，請欣賞", "纯音乐，请欣赏", "纯音乐请欣赏",
        "此歌曲为没有填词的纯音乐", "此歌曲為沒有填詞的純音樂", "instrumental"
    ];

    private static readonly string[] TransientMarkers =
    [
        "歌词加载中", "歌詞載入中", "歌词制作中"
    ];

    private const string Kana = "[ぁ-ゖァ-ヺｦ-ﾟーゝゞヽヾ\u3099\u309A]+";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\s*[（(][^（）()]*[\p{IsCJKUnifiedIdeographs}][^（）()]*[）)]\s*$")]
    private static partial Regex TranslationSuffix();

    [GeneratedRegex("现场|現場|伴奏|翻唱|混音|重制|重製|倍速|live|remix|cover|acoustic|instrumental",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffix();

    [GeneratedRegex(@"\(" + Kana + @"\)|（" + Kana + @"）")]
    private static partial Regex KanaAnnotation();

    [GeneratedRegex(@"[（(](?<inner>[^（）()]+)[)）]")]
    private static partial Regex TranslationBracket();

    [GeneratedRegex(@"^" + Kana + @"$")]
    private static partial Regex KanaOnly();
}
