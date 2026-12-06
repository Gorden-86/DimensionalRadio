using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// 从酷狗 KRC 里挖罗马音。
/// KRC 用一行 [language:base64] 塞着逐音节语言数据：type 0 是音译（罗马音），
/// type 1 是行译文。解析库只读 type 1，罗马音一直被扔掉，只能自己取。
/// 取出来拼成带时间戳的 LRC，再交给主歌词按时间贴。
/// </summary>
internal static partial class KugouRomanization
{
    // 三位数分钟的畸形时间戳会让格式化溢出，超过这个一律不认。
    private const long MaxTimestampMs = 999L * 60 * 1000 + 59_999;

    /// <summary>
    /// 返回带时间戳的罗马音文本；没有这段、解析炸了、或者行数和正文对不上就返回 null。
    /// 行数对不上不能猜 —— 只能靠行序对齐，错一行整首都会错位。
    /// </summary>
    internal static string? Extract(string? krc)
    {
        if (string.IsNullOrWhiteSpace(krc)) return null;

        var tag = LanguageTag().Match(krc);
        if (!tag.Success) return null;

        KrcLanguage? payload;
        try
        {
            payload = JsonSerializer.Deserialize<KrcLanguage>(Convert.FromBase64String(tag.Groups[1].Value));
        }
        catch (Exception exception) when (exception is FormatException or JsonException or NotSupportedException)
        {
            return null;
        }

        var rows = payload?.Content?.FirstOrDefault(entry => entry.Type == 0)?.LyricContent;
        if (rows is not { Count: > 0 }) return null;

        var times = LineTime().Matches(krc);
        if (times.Count != rows.Count) return null;

        var stamps = new long[times.Count];

        for (var index = 0; index < times.Count; index++)
        {
            if (!long.TryParse(times[index].Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                || ms > MaxTimestampMs)
            {
                return null;
            }

            stamps[index] = ms;
        }

        var builder = new StringBuilder();
        var hasLines = false;

        for (var index = 0; index < rows.Count; index++)
        {
            var text = string.Concat(rows[index] ?? []).Trim();
            if (text.Length == 0) continue;

            if (!hasLines)
            {
                // KRC 有 [offset:] 的话原样带上，罗马音和正文才用同一个时间基准。
                foreach (Match offset in OffsetTag().Matches(krc))
                    builder.Append(offset.Value.TrimEnd('\r')).Append('\n');

                hasLines = true;
            }

            var ms = stamps[index];
            builder.Append('[')
                .Append((ms / 60_000).ToString("D2", CultureInfo.InvariantCulture))
                .Append(':')
                .Append(((ms % 60_000) / 1000).ToString("D2", CultureInfo.InvariantCulture))
                .Append('.')
                .Append((ms % 1000).ToString("D3", CultureInfo.InvariantCulture))
                .Append(']')
                .Append(text)
                .Append('\n');
        }

        return hasLines ? builder.ToString() : null;
    }

    [GeneratedRegex(@"\[language:([A-Za-z0-9+/=]+)\]")]
    private static partial Regex LanguageTag();

    [GeneratedRegex(@"^\[offset:[^\]]+\]", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTag();

    /// <summary>KRC 正文行首的时间戳，形如 [123456,789]，单位毫秒。</summary>
    [GeneratedRegex(@"^\[(\d+),\d+\]", RegexOptions.Multiline)]
    private static partial Regex LineTime();

    private sealed class KrcLanguage
    {
        [JsonPropertyName("content")]
        public List<KrcLanguageEntry>? Content { get; init; }
    }

    private sealed class KrcLanguageEntry
    {
        [JsonPropertyName("lyricContent")]
        public List<List<string>?>? LyricContent { get; init; }

        [JsonPropertyName("type")]
        public int Type { get; init; }
    }
}
