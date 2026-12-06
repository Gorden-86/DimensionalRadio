using System.Net.Http;
using System.Text.RegularExpressions;
using System.Xml;
using Lyricify.Lyrics.Decrypter.Qrc;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Helpers.General;
using Lyricify.Lyrics.Models;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// QQ 音乐一次取三轨：正文 QRC、译文、罗马音。
///
/// 歌词库的 <c>Api.GetLyricsAsync</c> 把接口返回的 contentroma 解出来又扔了，只留正文和译文。
/// 这里按它同一条请求自己走一遍，把三轨都留下；解压、嵌套 XML 的套路和库里一致。
/// </summary>
internal static partial class QqLyricsClient
{
    private const string Url = "https://c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg";

    /// <summary>接口里的轨名映射：原始 XML 用 content/contentts/contentroma，解开后嵌一层 Lyric_1。</summary>
    private static readonly Dictionary<string, string> TrackNames = new()
    {
        ["content"] = "orig",
        ["contentts"] = "ts",
        ["contentroma"] = "roma",
        ["Lyric_1"] = "lyric"
    };

    private static readonly HttpClient Http = CreateHttp();

    /// <summary>取一首歌的三轨。接口没回正文就返回 null，交给调用方走旧接口。</summary>
    public static async Task<QqLyrics?> FetchAsync(string id, CancellationToken token)
    {
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["version"] = "15",
            ["miniversion"] = "82",
            ["lrctype"] = "4",
            ["musicid"] = id
        });

        using var response = await Http.PostAsync(Url, body, token);
        if (!response.IsSuccessStatusCode) return null;

        // 接口会在 XML 里塞注释，不先剥掉解析器认不出来。
        var xml = (await response.Content.ReadAsStringAsync(token)).Replace("<!--", "").Replace("-->", "");

        var nodes = new Dictionary<string, XmlNode>();

        try
        {
            XmlUtils.RecursionFindElement(XmlUtils.Create(xml), TrackNames, nodes);
        }
        catch (XmlException)
        {
            return null;
        }

        string? main = null, trans = null, roma = null;

        foreach (var (name, node) in nodes)
        {
            var text = Track(node.InnerText);
            if (text is null) continue;

            switch (name)
            {
                case "orig": main = text; break;
                case "ts": trans = text; break;
                case "roma": roma = text; break;
            }
        }

        if (string.IsNullOrWhiteSpace(main)) return null;

        return new QqLyrics(main, trans, RomanizationMap(roma));
    }

    /// <summary>
    /// 一轨的内容。多数是十六进制加密的 QRC，解出来还可能再包一层 LyricInfos；
    /// 译文偶尔给明文 LRC，解密会先失败，那就直接当文本用。
    /// </summary>
    private static string? Track(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string decrypted;

        try
        {
            decrypted = Decrypter.DecryptLyrics(raw) ?? "";
        }
        catch (FormatException)
        {
            if (!TypeHelper.IsLyricsType(raw, LyricsTypes.Lrc)) return null;
            decrypted = raw;
        }
        catch
        {
            return null;
        }

        if (decrypted.Length == 0) return null;
        if (!decrypted.Contains("<?xml")) return decrypted;

        try
        {
            var nodes = new Dictionary<string, XmlNode>();
            XmlUtils.RecursionFindElement(XmlUtils.Create(decrypted), TrackNames, nodes);
            return nodes.TryGetValue("lyric", out var node) ? node.Attributes?["LyricContent"]?.InnerText : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// 罗马音轨同样是逐音节 QRC：<c>[4288,3888]Okay (4288,776)ta (5296,168)chi…</c>。
    /// 把音节标记抹掉、空格收一收，就剩这一行该显示的罗马音；行首时间拿来和正文对齐。
    /// </summary>
    private static SortedDictionary<int, string>? RomanizationMap(string? qrc)
    {
        if (string.IsNullOrWhiteSpace(qrc)) return null;

        var map = new SortedDictionary<int, string>();

        foreach (var line in qrc.Split('\n'))
        {
            var match = LineStart().Match(line.Trim());
            if (!match.Success) continue;

            var text = SyllableMark().Replace(match.Groups[2].Value, " ");
            text = Spaces().Replace(text, " ").Trim();
            if (text.Length == 0) continue;

            if (int.TryParse(match.Groups[1].Value, out var start)) map.TryAdd(start, text);
        }

        return map.Count > 0 ? map : null;
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://c.y.qq.com/");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        return client;
    }

    /// <summary>罗马音轨的行首：<c>[起始毫秒,时长]</c>，后面跟音节。</summary>
    [GeneratedRegex(@"^\[(\d+),\d+\](.*)$")]
    private static partial Regex LineStart();

    /// <summary>逐音节标记，形如 (11250,360)。</summary>
    [GeneratedRegex(@"\(\d+,\d+\)")]
    private static partial Regex SyllableMark();

    /// <summary>音节之间会留下连续空格，显示时收成一个。</summary>
    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}

/// <summary>QQ 一次取回的三轨；罗马音按行首毫秒贴着正文走。</summary>
internal sealed record QqLyrics(string Main, string? Trans, SortedDictionary<int, string>? Romanization);
