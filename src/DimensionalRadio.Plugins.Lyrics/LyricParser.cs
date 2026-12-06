using System.Text;
using DimensionalRadio.Plugins;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Helpers.Optimization;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Parsers;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// 把歌词库解析出来的东西换成插件契约里的文档。
///
/// 歌词库给的是各源原始行：时间轴长短不一、译文单独一份、占位行也混在里面。
/// 这里统一排序、补结束时间、夹逐字、清噪声，出来的东西宿主可以直接拿去对进度。
/// 标准 LRC 的逐字标签歌词库不认，这里自己补一遍。
/// </summary>
internal static class LyricParser
{
    /// <summary>末行既没结束时间也没曲目时长时，往后补这么长。</summary>
    private const double TailSeconds = 5;

    /// <summary>LRC 里 &lt;mm:ss.xx&gt; 的逐字标记，歌词库会原样留在正文里。</summary>
    private sealed record LrcWord(int StartMs, string Text);

    /// <summary>一行增强型 LRC：行首时间 + 行内 &lt;时间&gt; 切出来的字块。</summary>
    private sealed record LrcLine(int StartMs, string Text, IReadOnlyList<LrcWord> Words);

    /// <summary>译文/音译先解析成「起始毫秒 → 一行字」，合并时按时间贴回主行。</summary>
    public static SortedDictionary<int, string>? TranslationMap(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // QQ 的译文是 QRC，其他家都是 LRC，看内容判断比猜来源稳。
        var data = TypeHelper.IsLyricsType(text, LyricsTypes.Qrc) ? QrcParser.Parse(text) : LrcParser.Parse(text);

        var map = new SortedDictionary<int, string>();

        foreach (var line in data.Lines ?? [])
        {
            if (line.StartTime is not { } start) continue;

            var content = line.Text?.Trim();
            if (string.IsNullOrWhiteSpace(content)) continue;

            map.TryAdd(start, content);
        }

        return map.Count > 0 ? map : null;
    }

    public static LyricDocument? Build(LyricsData data, string source, double? durationSeconds, CleaningOptions options,
        SortedDictionary<int, string>? translations = null, SortedDictionary<int, string>? romanizations = null,
        string? enhancedLrc = null)
    {
        var infos = data.Lines;

        if (infos is not { Count: > 0 }) return null;

        var lrcLines = ParseEnhancedLrc(enhancedLrc);

        // 占位行先丢：网易云没词时回一行「[00:00.00]暂无歌词」，它带着时间戳能骗过解析。
        var presentable = options.HidePlaceholders
            ? infos.Where(line => !LyricCleaning.IsPlaceholder(line.Text)).ToList()
            : infos;

        if (presentable.Count == 0) return null;

        // 前奏里的「作词 : 某某」不是歌词，留着会让第一句一直不对。
        var infoFlags = options.FilterInfoLines ? InfoLines.CheckInfoLines(presentable) : null;

        var drafts = new List<(ILineInfo Info, int StartMs)>(presentable.Count);

        for (var i = 0; i < presentable.Count; i++)
        {
            if (infoFlags is not null && infoFlags[i]) continue;
            if (presentable[i].StartTime is not { } start) continue;
            if (string.IsNullOrWhiteSpace(presentable[i].Text)) continue;

            drafts.Add((presentable[i], start));
        }

        if (drafts.Count == 0) return null;

        // 按时间排好，结束时间才补得对；有的源给的顺序是乱的。
        drafts.Sort((left, right) => left.StartMs.CompareTo(right.StartMs));

        // 歌词库可能按 offset 整体挪过时间，拿最近的一条对齐，逐字时间不会差一截。
        var lrcShift = lrcLines is { Count: > 0 }
            ? drafts.MinBy(line => Math.Abs(line.StartMs - lrcLines[0].StartMs)).StartMs - lrcLines[0].StartMs
            : 0;

        // 整首歌检测日语：只要有 2 行及以上原文含假名，就判定为日语歌——
        // 整首原文、逐字与和声全部跳过繁转简（避免把纯汉字日语行或逐字日本汉字误转），仅中文译文正常繁转简。
        var kanaLineCount = 0;
        foreach (var (info, _) in drafts)
        {
            if (LyricCleaning.ContainsKana(info.Text) && ++kanaLineCount >= 2) break;
        }
        var originalOptions = kanaLineCount >= 2 && options.ToSimplified
            ? options with { ToSimplified = false }
            : options;
        var romanOptions = options.ToSimplified ? options with { ToSimplified = false } : options;

        var lines = new List<LyricLine>(drafts.Count);

        for (var i = 0; i < drafts.Count; i++)
        {
            var (info, startMs) = drafts[i];
            var start = startMs / 1000.0;

            var end = info.EndTime is { } stop && stop > startMs
                ? stop / 1000.0
                : NextStart(drafts, i) ?? durationSeconds ?? start + TailSeconds;

            if (end <= start) end = start + 0.01;

            var lrcLine = FindLrcLine(lrcLines, startMs - lrcShift);
            var rawText = lrcLine?.Text ?? StripLrcWordTags(info.Text);
            var translation = Pick(info is IFullLineInfo full ? full.ChineseTranslation : null, translations, startMs, i, drafts.Count);

            var text = LyricCleaning.CleanLine(rawText, originalOptions, translation);
            if (text.Length == 0) continue;

            translation = LyricCleaning.IsBlankPlaceholder(translation)
                ? null
                : LyricCleaning.CleanLine(translation, options);

            var romanization = Pick(info is IFullLineInfo { Pronunciation: { } pronunciation } ? pronunciation : null,
                romanizations, startMs, i, drafts.Count);

            romanization = LyricCleaning.IsBlankPlaceholder(romanization)
                ? null
                : LyricCleaning.CleanLine(romanization, romanOptions);

            var words = lrcLine is null
                ? Words(info, start, end, originalOptions, translation)
                : Words(lrcLine.Words, startMs - lrcLine.StartMs, start, end, originalOptions, translation);

            lines.Add(new LyricLine(start, end, text, translation, romanization, words,
                Background(info, start, end, originalOptions)));
        }

        return lines.Count > 0 ? new LyricDocument(lines, source) : null;
    }

    /// <summary>
    /// 同一句里的背景和声。TTML 把它塞在主行的 SubLine 里，主行正文不该带着它一起上屏，
    /// 拆出来单独一行小字，逐字时间也是它自己那份 —— 和声常常比主声部早开口，不能按主行的窗口夹。
    /// </summary>
    private static LyricBackground? Background(ILineInfo info, double start, double end, CleaningOptions options)
    {
        if (info.SubLine is not { } sub) return null;

        var text = LyricCleaning.CleanLine(sub.Text, options);
        if (text.Length == 0) return null;

        var echoStart = sub.StartTime is { } echoFrom ? echoFrom / 1000.0 : start;
        var echoEnd = sub.EndTime is { } echoTo ? echoTo / 1000.0 : end;

        return new LyricBackground(text, Words(sub, Math.Min(start, echoStart), Math.Max(end, echoEnd), options, null));
    }

    /// <summary>
    /// 逐字：先按行窗口夹，QRC 那种把音节写成相对行起偏移的要还原，
    /// 夹完没长度的音节丢掉，不然擦亮会被行外的片段拖住。
    /// </summary>
    private static IReadOnlyList<LyricWord> Words(ILineInfo info, double start, double end, CleaningOptions options,
        string? translation)
    {
        if (info is not SyllableLineInfo { Syllables: { Count: > 0 } syllables }) return [];

        var raw = syllables
            .Select(syllable => new LyricWord(syllable.StartTime / 1000.0, syllable.EndTime / 1000.0, syllable.Text))
            .OrderBy(word => word.Start)
            .ToArray();

        var offset = raw[^1].End <= start && raw[^1].End > raw[0].Start ? start : 0d;

        var cleaned = new List<LyricWord>(raw.Length);

        foreach (var word in raw)
        {
            var wordStart = Math.Max(start, Math.Min(end, word.Start + offset));
            var wordEnd = Math.Max(start, Math.Min(end, word.End + offset));

            if (wordEnd < wordStart) (wordStart, wordEnd) = (wordEnd, wordStart);
            if (wordEnd <= wordStart || string.IsNullOrEmpty(word.Text)) continue;

            cleaned.Add(new LyricWord(wordStart, wordEnd, word.Text));
        }

        return LyricCleaning.CleanWords(cleaned, options, translation);
    }

    /// <summary>
    /// 增强型 LRC：行首还是 [mm:ss.xx]，行内用 &lt;mm:ss.xx&gt; 标每个字的起点。
    /// 歌词库只把它当普通文本，标签会留在正文里，这里把时间和字块拆出来。
    /// </summary>
    private static List<LrcLine>? ParseEnhancedLrc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.Contains('<')) return null;

        var lines = new List<LrcLine>();

        foreach (var sourceLine in raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = sourceLine.Trim();
            if (line.Length == 0 || line.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase)) continue;

            var times = new List<int>();
            var index = 0;

            while (TryLrcTag(line, index, '[', ']', out var ms, out var end))
            {
                times.Add(ms);
                index = end;
            }

            if (times.Count == 0) continue;

            var content = line[index..].Trim();
            if (content.Length == 0 || !content.Contains('<')) continue;

            var words = ParseLrcWords(content, times[0]);
            if (words.Count == 0) continue;

            var text = string.Concat(words.Select(word => word.Text));

            foreach (var start in times)
                lines.Add(new LrcLine(start, text, words));
        }

        if (lines.Count == 0) return null;

        lines.Sort((left, right) => left.StartMs.CompareTo(right.StartMs));
        return lines;
    }

    private static List<LrcWord> ParseLrcWords(string content, int lineStartMs)
    {
        var words = new List<LrcWord>();
        var builder = new StringBuilder();
        var start = lineStartMs;
        var tagged = false;
        var index = 0;

        while (index < content.Length)
        {
            if (content[index] == '<' && TryLrcTag(content, index, '<', '>', out var ms, out var end))
            {
                if (builder.Length > 0)
                {
                    words.Add(new LrcWord(start, builder.ToString()));
                    builder.Clear();
                }

                start = ms;
                tagged = true;
                index = end;
                continue;
            }

            builder.Append(content[index]);
            index++;
        }

        if (builder.Length > 0) words.Add(new LrcWord(start, builder.ToString()));

        return tagged ? words : [];
    }

    /// <summary>读一个 [..] 或 &lt;..&gt; 时间标签；元数据标签读不出来就当没有。</summary>
    private static bool TryLrcTag(string text, int index, char open, char close, out int milliseconds, out int end)
    {
        milliseconds = 0;
        end = index;

        if (index >= text.Length || text[index] != open) return false;

        var stop = text.IndexOf(close, index + 1);
        if (stop < 0) return false;

        if (!TryLrcTime(text[(index + 1)..stop], out milliseconds)) return false;

        end = stop + 1;
        return true;
    }

    private static bool TryLrcTime(string body, out int milliseconds)
    {
        milliseconds = 0;

        var dot = body.IndexOf('.');
        var fraction = string.Empty;
        if (dot >= 0)
        {
            fraction = body[(dot + 1)..];
            body = body[..dot];
        }

        var parts = body.Split(':');
        if (parts.Length is < 2 or > 3) return false;

        var hours = 0;
        var minutesIndex = 0;

        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], out hours)) return false;
            minutesIndex = 1;
        }

        if (!int.TryParse(parts[minutesIndex], out var minutes) ||
            !int.TryParse(parts[minutesIndex + 1], out var seconds))
        {
            return false;
        }

        if (hours < 0 || minutes < 0 || minutes > 59 || seconds < 0 || seconds > 59) return false;

        var fractionMs = 0;
        if (fraction.Length > 0)
        {
            if (fraction.Any(character => character is < '0' or > '9')) return false;

            fractionMs = fraction.Length switch
            {
                1 => int.Parse(fraction) * 100,
                2 => int.Parse(fraction) * 10,
                _ => int.Parse(fraction[..3])
            };
        }

        milliseconds = ((hours * 60 + minutes) * 60 + seconds) * 1000 + fractionMs;
        return true;
    }

    /// <summary>行里没匹配上增强 LRC 时，至少把 &lt;..&gt; 标签从正文里清掉。</summary>
    private static string StripLrcWordTags(string text)
    {
        if (text.Length == 0 || !text.Contains('<')) return text;

        var builder = new StringBuilder(text.Length);
        var index = 0;

        while (index < text.Length)
        {
            if (text[index] == '<' && TryLrcTag(text, index, '<', '>', out _, out var end))
            {
                index = end;
                continue;
            }

            builder.Append(text[index]);
            index++;
        }

        return builder.ToString();
    }

    private static LrcLine? FindLrcLine(List<LrcLine>? lines, int startMs)
    {
        if (lines is not { Count: > 0 }) return null;

        LrcLine? best = null;
        var distance = int.MaxValue;

        foreach (var line in lines)
        {
            var delta = Math.Abs(line.StartMs - startMs);

            if (delta < distance)
            {
                distance = delta;
                best = line;
            }

            if (line.StartMs > startMs + 500) break;
        }

        return distance <= 500 ? best : null;
    }

    private static IReadOnlyList<LyricWord> Words(IReadOnlyList<LrcWord> raw, int shiftMs, double start, double end,
        CleaningOptions options, string? translation)
    {
        if (raw.Count == 0) return [];

        var cleaned = new List<LyricWord>(raw.Count);

        for (var i = 0; i < raw.Count; i++)
        {
            var wordStart = (raw[i].StartMs + shiftMs) / 1000.0;
            var wordEnd = i + 1 < raw.Count
                ? (raw[i + 1].StartMs + shiftMs) / 1000.0
                : end;

            wordStart = Math.Max(start, Math.Min(end, wordStart));
            wordEnd = Math.Max(start, Math.Min(end, wordEnd));

            if (wordEnd <= wordStart || string.IsNullOrEmpty(raw[i].Text)) continue;

            cleaned.Add(new LyricWord(wordStart, wordEnd, raw[i].Text));
        }

        return LyricCleaning.CleanWords(cleaned, options, translation);
    }

    /// <summary>时间戳精度不一致时能容忍的偏差，超了就别乱贴。</summary>
    private const int TimeToleranceMs = 200;

    /// <summary>优先用行里自带的，没有就按时间查表；整份行数刚好对得上时按顺序贴。</summary>
    private static string? Pick(string? builtIn, SortedDictionary<int, string>? map, int startMs, int index, int total)
    {
        if (!string.IsNullOrWhiteSpace(builtIn)) return builtIn;
        if (map is null) return null;

        if (map.TryGetValue(startMs, out var exact)) return exact;

        // 正文和译文的时间戳精度经常不一样（毫秒对百分秒），差几毫秒就精确不上。
        // 只认精确等于把译文丢了，退一步取最近的那行，超出容忍范围才放弃。
        string? nearest = null;
        var distance = int.MaxValue;

        foreach (var (lineStart, text) in map)
        {
            var delta = Math.Abs(lineStart - startMs);

            if (delta < distance)
            {
                distance = delta;
                nearest = text;
            }
            else if (lineStart > startMs)
            {
                break;
            }
        }

        if (distance <= TimeToleranceMs) return nearest;

        return map.Count == total ? map.Values.ElementAt(index) : null;
    }

    private static double? NextStart(List<(ILineInfo Info, int StartMs)> lines, int index)
    {
        for (var i = index + 1; i < lines.Count; i++)
        {
            if (lines[i].Info.StartTime is { } start) return start / 1000.0;
        }

        return null;
    }
}
