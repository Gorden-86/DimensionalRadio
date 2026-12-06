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

    /// <summary>生成标题的比较键：去译名后缀、去 feat.、去标点空白、繁转简、转小写。</summary>
    public static string Key(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;

        var text = ToHalfWidth(title).Trim();
        text = StripTranslationSuffix(text);
        text = StripTrailingFeaturing(text);
        return ChineseText.ToSimplified(Compact(text));
    }

    /// <summary>生成歌手的比较键：只留主歌手，同样做繁简归一。</summary>
    public static string ArtistKey(string? artist)
    {
        var primary = SplitArtists(artist).FirstOrDefault() ?? string.Empty;
        return ChineseText.ToSimplified(Compact(ToHalfWidth(primary)));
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
    /// 去掉末尾「（中文译名）」。括号里出现版本词就不动，否则 "God knows...（现场版）" 会被洗成另一首歌。
    /// </summary>
    private static string StripTranslationSuffix(string text)
    {
        var match = TranslationSuffix.Match(text);
        if (!match.Success || VersionWord.IsMatch(match.Value)) return text;
        return text[..match.Index].TrimEnd();
    }

    private static string StripTrailingFeaturing(string text)
    {
        var match = TrailingFeaturing.Match(text);
        return match.Success ? text[..match.Index].TrimEnd() : text;
    }

    // 末尾括号里至少含一个汉字，才当成译名。括号内的版本词单独判断，见 VersionWord。
    private static readonly Regex TranslationSuffix = new(
        @"\s*[（(][^（）()]*\p{IsCJKUnifiedIdeographs}[^（）()]*[）)]\s*$",
        RegexOptions.Compiled);

    // 这些词说明括号里是版本或演出信息，不是译名。
    private static readonly Regex VersionWord = new(
        @"现场|現場|伴奏|翻唱|混音|重制|重製|倍速|片段|前奏|live|remix|cover|acoustic|instrumental|inst\b|off vocal|tv size|short",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 括号外的 feat.：从右往左找最后一个，保证 "A feat. B" 整段砍掉。
    private static readonly Regex TrailingFeaturing = new(
        @"\s+(?:feat\.|ft\.)\s+[^()（）]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
