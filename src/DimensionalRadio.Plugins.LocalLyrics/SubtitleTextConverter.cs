// 字幕转歌词：把 SubRip（.srt）与 SubStation Alpha（.ass / .ssa）归一化为标准 LRC 文本。
// 保留毫秒级时间轴，清理序号、样式覆盖块与 HTML 标签；ASS 的卡拉 OK 逐字标签也一并转为增强型 LRC。
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Plugins.LocalLyrics;

internal static class SubtitleTextConverter
{
    private static readonly Regex Clock = new(
        @"^\s*(?<h>\d{1,3}):(?<m>\d{1,2}):(?<s>\d{1,2})(?:[.,](?<f>\d{1,3}))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OverrideBlock = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex KaraokeTag = new(@"\{[^{}]*\\(?:k|kf|ko|K)(\d+)[^{}]*\}", RegexOptions.Compiled);
    private static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.Compiled);

    internal enum AssTrackRole { Main, Translation, Romanization }

    internal sealed record AssCue(long StartMs, long EndMs, AssTrackRole Role, string Text, IReadOnlyList<LyricWord> Words);

    /// <summary>
    /// 按 ASS 的 Style 标签分轨解析（原文 / 译文 / 罗马音），同时保留 End 时间和卡拉 OK 逐字标签。
    /// 若不是 ASS 格式返回 null。
    /// </summary>
    public static List<AssCue>? TryParseAssCues(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !LooksLikeAss(text)) return null;

        var cues = new List<AssCue>();
        var inEvents = false;
        var fieldCount = 10;
        var startIndex = 1;
        var endIndex = 2;
        var styleIndex = 3;
        var textIndex = 9;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('['))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents) continue;

            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var names = line["Format:".Length..].Split(',').Select(name => name.Trim()).ToArray();
                fieldCount = names.Length;
                startIndex = Array.FindIndex(names, name => name.Equals("Start", StringComparison.OrdinalIgnoreCase));
                endIndex = Array.FindIndex(names, name => name.Equals("End", StringComparison.OrdinalIgnoreCase));
                styleIndex = Array.FindIndex(names, name => name.Equals("Style", StringComparison.OrdinalIgnoreCase));
                textIndex = Array.FindIndex(names, name => name.Equals("Text", StringComparison.OrdinalIgnoreCase));
                continue;
            }

            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            if (fieldCount <= 0 || startIndex < 0 || textIndex < 0) continue;

            var fields = line["Dialogue:".Length..].Split(',', fieldCount);
            if (fields.Length <= Math.Max(startIndex, textIndex)) continue;
            if (!TryParseClock(fields[startIndex], out var startMs)) continue;

            long endMs = startMs + 3000;
            if (endIndex >= 0 && endIndex < fields.Length && TryParseClock(fields[endIndex], out var parsedEnd) && parsedEnd > startMs)
                endMs = parsedEnd;

            var style = styleIndex >= 0 && styleIndex < fields.Length ? fields[styleIndex].Trim() : string.Empty;
            var role = ClassifyStyle(style);
            var rawText = fields[textIndex];

            string plain = string.Empty;
            var words = role == AssTrackRole.Main && KaraokeTag.IsMatch(rawText)
                ? ExtractAssKaraokeWords(startMs, rawText, out plain)
                : [];
            var content = words.Count > 0 ? plain : Clean(rawText);
            if (content.Length == 0) continue;

            cues.Add(new AssCue(startMs, endMs, role, content, words));
        }

        return cues.Count > 0 ? cues : null;
    }

    private static AssTrackRole ClassifyStyle(string style)
    {
        if (string.IsNullOrWhiteSpace(style)) return AssTrackRole.Main;
        var lower = style.ToLowerInvariant();

        if (lower.Contains("roma") || lower.Contains("pinyin") || lower.Contains("furigana") ||
            lower.Contains("罗马") || lower.Contains("音译") || lower.Contains("注音") ||
            HasTokenSuffix(lower, "ro") || HasTokenSuffix(lower, "py"))
            return AssTrackRole.Romanization;

        if (lower.Contains("chs") || lower.Contains("cht") || lower.Contains("trans") ||
            lower.Contains("zh") || lower.Contains("cn") ||
            lower.Contains("中文") || lower.Contains("翻译") || lower.Contains("译文") ||
            lower.Contains("简体") || lower.Contains("繁体") ||
            HasTokenSuffix(lower, "sc") || HasTokenSuffix(lower, "tc") || HasTokenSuffix(lower, "ch"))
            return AssTrackRole.Translation;

        return AssTrackRole.Main;
    }

    private static bool HasTokenSuffix(string lower, string suffix)
    {
        if (!lower.EndsWith(suffix, StringComparison.Ordinal)) return false;
        if (lower.Length == suffix.Length) return true;
        var prev = lower[^(suffix.Length + 1)];
        return prev is '_' or '-' or ' ' or '.' || char.IsDigit(prev) ||
               lower.EndsWith("op" + suffix, StringComparison.Ordinal) ||
               lower.EndsWith("ed" + suffix, StringComparison.Ordinal);
    }

    private static List<LyricWord> ExtractAssKaraokeWords(long lineStartMs, string rawText, out string plain)
    {
        var matches = KaraokeTag.Matches(rawText);
        var words = new List<LyricWord>(matches.Count);
        var sb = new StringBuilder();
        var cursorMs = lineStartMs;

        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var cs = int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : 0;
            var segStart = match.Index + match.Length;
            var segEnd = i + 1 < matches.Count ? matches[i + 1].Index : rawText.Length;
            var seg = Clean(rawText[segStart..segEnd]);
            var nextMs = cursorMs + Math.Max(10, cs * 10L);
            if (seg.Length > 0)
            {
                words.Add(new LyricWord(cursorMs / 1000.0, nextMs / 1000.0, seg));
                sb.Append(seg);
            }

            cursorMs += cs * 10L;
        }

        plain = sb.ToString().Trim();
        return words;
    }

    /// <summary>转成标准（或增强型逐字）LRC 文本；不可识别时返回 null。</summary>
    public static string? TryConvert(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lines = LooksLikeAss(text) ? ConvertAss(text) : ConvertSrt(text);
        return lines.Count > 0 ? string.Join('\n', lines) : null;
    }

    private static bool LooksLikeAss(string text) =>
        text.Contains("[Events]", StringComparison.OrdinalIgnoreCase) &&
        text.Contains("Dialogue:", StringComparison.OrdinalIgnoreCase);

    private static List<string> ConvertSrt(string text)
    {
        var lines = new List<string>();
        var cue = new List<string>();
        long? start = null;

        void Flush()
        {
            var content = Clean(string.Join(' ', cue));
            if (start is { } begin && content.Length > 0) lines.Add(FormatLrcLine(begin, content));
            cue.Clear();
            start = null;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (line.Contains("-->", StringComparison.Ordinal))
            {
                var halves = line.Split("-->", 2);
                if (TryParseClock(halves[0], out var begin))
                {
                    Flush();
                    start = begin;
                    continue;
                }
            }

            if (start is not null) cue.Add(line);
        }

        Flush();
        return lines;
    }

    private static List<string> ConvertAss(string text)
    {
        var lines = new List<string>();
        var inEvents = false;
        var fieldCount = 10;
        var startIndex = 1;
        var textIndex = 9;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('['))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents) continue;

            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var names = line["Format:".Length..].Split(',').Select(name => name.Trim()).ToArray();
                fieldCount = names.Length;
                startIndex = Array.FindIndex(names, name => name.Equals("Start", StringComparison.OrdinalIgnoreCase));
                textIndex = Array.FindIndex(names, name => name.Equals("Text", StringComparison.OrdinalIgnoreCase));
                continue;
            }

            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            if (fieldCount <= 0 || startIndex < 0 || textIndex < 0) continue;

            var fields = line["Dialogue:".Length..].Split(',', fieldCount);
            if (fields.Length <= Math.Max(startIndex, textIndex)) continue;
            if (!TryParseClock(fields[startIndex], out var begin)) continue;

            var rawText = fields[textIndex];
            // 含卡拉 OK 逐字标签时转为增强型 LRC，保留逐字时间轴。
            if (KaraokeTag.IsMatch(rawText))
            {
                var enhanced = ConvertAssKaraoke(begin, rawText);
                if (enhanced is not null)
                {
                    lines.Add(enhanced);
                    continue;
                }
            }

            var content = Clean(rawText);
            if (content.Length > 0) lines.Add(FormatLrcLine(begin, content));
        }

        return lines;
    }

    private static string? ConvertAssKaraoke(long lineStartMs, string rawText)
    {
        var matches = KaraokeTag.Matches(rawText);
        if (matches.Count == 0) return null;

        var sb = new StringBuilder();
        sb.Append(FormatStamp(lineStartMs, '[', ']'));
        var cursorMs = lineStartMs;
        var hasText = false;

        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var cs = int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : 0;
            var segStart = match.Index + match.Length;
            var segEnd = i + 1 < matches.Count ? matches[i + 1].Index : rawText.Length;
            var seg = Clean(rawText[segStart..segEnd]);
            if (seg.Length > 0)
            {
                sb.Append(FormatStamp(cursorMs, '<', '>'));
                sb.Append(seg);
                hasText = true;
            }

            cursorMs += cs * 10L;
        }

        if (!hasText) return null;
        sb.Append(FormatStamp(cursorMs, '<', '>'));
        return sb.ToString();
    }

    private static string Clean(string text)
    {
        var cleaned = OverrideBlock.Replace(text, string.Empty);
        cleaned = HtmlTag.Replace(cleaned, string.Empty);
        cleaned = cleaned.Replace("\\N", " ").Replace("\\n", " ").Replace("\\h", " ");
        return WebUtility.HtmlDecode(cleaned).Trim();
    }

    private static bool TryParseClock(string value, out long milliseconds)
    {
        milliseconds = 0;
        var match = Clock.Match(value);
        if (!match.Success) return false;

        var fraction = match.Groups["f"].Value;
        var fracMs = fraction.Length == 0 ? 0 : int.Parse(fraction, CultureInfo.InvariantCulture) * (fraction.Length switch
        {
            1 => 100,
            2 => 10,
            _ => 1
        });

        milliseconds = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture) * 3_600_000L
                     + int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) * 60_000L
                     + int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) * 1_000L
                     + fracMs;
        return true;
    }

    private static string FormatLrcLine(long milliseconds, string content) =>
        FormatStamp(milliseconds, '[', ']') + content;

    private static string FormatStamp(long milliseconds, char open, char close) =>
        $"{open}{milliseconds / 60_000:00}:{milliseconds / 1_000 % 60:00}.{milliseconds % 1_000:000}{close}";
}
