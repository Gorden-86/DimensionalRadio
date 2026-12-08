using System.Text;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Core.Media;

/// <summary>
/// 把播放器给的脏标题洗成可以用来查库的键。
///
/// 规则不多，都是有依据的：
/// 1. 末尾的中文括号译名去掉，但括号里写的是现场版、伴奏、翻唱这类版本信息时保留 —— 版本不同就是另一首。
/// 2. 括号外挂着的 feat. 去掉，合作歌手对不上主库。
/// 3. 全角转半角、去掉标点和空白、统一小写，得到紧凑比较键。
///
/// 界面永远显示播放器原文，这里只产出比较用的字符串。
/// 规则来源：AF Media Bar 的歌词检索清洗规则（MIT），按次元电台的需要重写，没有直接复制代码。
/// </summary>
public static class SongTitleNormalizer
{
    // 按长度从长到短匹配，避免 " / " 被 "/" 抢先截断。
    private static readonly string[] ArtistSeparators =
    [
        " feat. ", " feat ", " ft. ", " / ", " & ", " × ", " x ",
        "/", "、", ",", "，", "&", "×", "vs."
    ];

    /// <summary>生成标题的比较键：去译名/副标题/feat 括号后缀、去括号外 feat.、去标点空白、繁转简、转小写。</summary>
    public static string Key(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;

        var text = ToHalfWidth(title).Trim();
        text = StripTitleSuffixes(text);
        return ChineseText.ToSimplified(Compact(text));
    }

    /// <summary>生成歌手的比较键：只留主歌手、去末尾括号别名/读音，同样做繁简归一。</summary>
    public static string ArtistKey(string? artist)
    {
        var primary = SplitArtists(artist).FirstOrDefault() ?? string.Empty;
        primary = StripTrailingParentheticalAliases(ToHalfWidth(primary).Trim());
        return ChineseText.ToSimplified(Compact(primary));
    }

    /// <summary>启动时调一次，把繁简词典读进内存。</summary>
    public static void WarmUp() => ChineseText.WarmUp();

    /// <summary>按常见分隔符把歌手串拆开，去重后保持原顺序。</summary>
    public static IReadOnlyList<string> SplitArtists(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return [];

        var text = ToHalfWidth(artist);
        var parts = new List<string>();
        var start = 0;

        for (var index = 0; index < text.Length;)
        {
            var separator = ArtistSeparators.FirstOrDefault(candidate =>
                text.AsSpan(index).StartsWith(candidate, StringComparison.OrdinalIgnoreCase));

            if (separator is null)
            {
                index++;
                continue;
            }

            Add(text[start..index]);
            index += separator.Length;
            start = index;
        }

        Add(text[start..]);
        return parts;

        void Add(string value)
        {
            value = value.Trim();
            if (value.Length > 0 && !parts.Contains(value, StringComparer.OrdinalIgnoreCase)) parts.Add(value);
        }
    }

    /// <summary>比较键就是剔掉一切非文字字符的小写串："God knows..." 和 "God knows" 落到同一个键。</summary>
    private static string Compact(string text)
    {
        var builder = new StringBuilder(text.Length);

        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    private static string ToHalfWidth(string text) => text.Normalize(NormalizationForm.FormKC);

    /// <summary>
    /// 循环剥离标题末尾的括号副标题/译名/feat 与括号外 feat.。
    /// 括号内含版本词（现场/伴奏/Remix 等）时保留，前缀为空时不动。
    /// </summary>
    private static string StripTitleSuffixes(string text)
    {
        while (text.Length > 0)
        {
            var next = StripTrailingFeaturing(text);
            if (next.Length != text.Length && next.Length > 0)
            {
                text = next;
                continue;
            }

            var match = TrailingBracketSuffix.Match(text);
            if (!match.Success) break;

            var prefix = text[..match.Index].TrimEnd();
            if (prefix.Length == 0) break;

            var inner = match.Groups["inner"].Value.Trim();
            if (BracketFeaturing.IsMatch(inner) || !VersionWord.IsMatch(inner))
            {
                text = prefix;
                continue;
            }

            break;
        }

        return text;
    }

    /// <summary>去掉歌手名末尾的括号别名/假名读音（如 "DECO*27 (デコ・ニーナ)" → "DECO*27"）。</summary>
    private static string StripTrailingParentheticalAliases(string text)
    {
        while (text.Length > 0)
        {
            var match = TrailingBracketSuffix.Match(text);
            if (!match.Success) break;

            var prefix = text[..match.Index].TrimEnd();
            if (prefix.Length == 0) break;

            text = prefix;
        }

        return text;
    }

    private static string StripTrailingFeaturing(string text)
    {
        var match = TrailingFeaturing.Match(text);
        return match.Success ? text[..match.Index].TrimEnd() : text;
    }

    // 末尾括号片段：支持 () / （） / [] / 【】，匹配非嵌套括号。
    private static readonly Regex TrailingBracketSuffix = new(
        @"\s*(?:[（(](?<inner>[^（）()]+)[）)]|[\[【](?<inner>[^\[\]【】]+)[\]】])\s*$",
        RegexOptions.Compiled);

    // 括号内以 feat./ft./featuring/with/prod./cv. 开头，一律按合作标注剥离。
    private static readonly Regex BracketFeaturing = new(
        @"^(?:feat\.?|ft\.?|featuring|with|prod\.?|cv\.?)(?:\s|$|:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 这些词说明括号里是版本或演出信息，不是译名或副标题，需要保留。
    private static readonly Regex VersionWord = new(
        @"现场|現場|伴奏|翻唱|混音|重制|重製|倍速|片段|前奏|钢琴|鋼琴|live|remix|cover|acoustic|instrumental|inst\b|off vocal|tv size|short|piano|ver\.|version|\bmix\b|\bedit\b|arrange",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 括号外的 feat.：从右往左找最后一个，保证 "A feat. B" 整段砍掉。
    private static readonly Regex TrailingFeaturing = new(
        @"\s+(?:feat\.?|ft\.?|featuring)\s+[^()（）\[\]【】]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
