using System.Text;
using System.Text.RegularExpressions;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// 按播放来源分流的清洗规则。不同播放器往 SMTC 塞的东西习惯不一样：
/// QQ 音乐把译名和假名全塞进括号，网易云自己就报站内标准名，浏览器和视频 App 的标题基本没法用。
/// 这里只决定"怎么清洗、要不要搜"，改不改快照、展示用什么都与它无关。
/// </summary>
internal static partial class LyricsSourcePolicy
{
    /// <summary>网易云客户端：曲名走站内标准名，基本不用剥。</summary>
    public static bool IsNetease(string? sourceId) =>
        ContainsAny(sourceId, "cloudmusic", "netease", "163music");

    /// <summary>QQ 音乐：译名和假名括号是它的习惯，清洗要走宽规则。</summary>
    public static bool IsQQMusic(string? sourceId) =>
        ContainsAny(sourceId, "qqmusic", "tencent");

    /// <summary>
    /// 这个来源要不要搜词。浏览器和视频 App 的 SMTC 标题是视频标题不是歌名，
    /// 搜出来也必然对不上进度，默认直接跳过。
    /// </summary>
    public static bool ShouldFetch(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return true;

        return !ContainsAny(sourceId, BrowserMarkers) && !ContainsAny(sourceId, VideoAppMarkers);
    }

    /// <summary>
    /// 按来源选标题清洗：QQ 音乐走宽规则剥别名括号，其余播放器沿用只剥尾部汉字译名的旧规则。
    /// 对没有标记的播放器不做任何标题格式假设。
    /// </summary>
    public static string CleanTitle(LyricRequest request)
    {
        if (IsQQMusic(request.PlaybackSourceId)) return WithoutAliases(request.Title);
        return LyricCleaning.WithoutTranslation(request.Title);
    }

    /// <summary>单个歌手的清洗，规则和标题一致。</summary>
    public static string CleanArtistName(string value, LyricRequest request) =>
        IsQQMusic(request.PlaybackSourceId) ? WithoutAliases(value) : LyricCleaning.WithoutTranslation(value);

    /// <summary>
    /// 把非开头的括号组当别名剥掉，支持嵌套括号成组剥，避免留下残缺括号。
    /// 开头括号（"(G)I-DLE" 这类艺名自带括号）和版本描述（Live、Ver.、TV size 等）保留。
    /// 剥完什么都不剩时退回原文。
    /// </summary>
    public static string WithoutAliases(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return string.Empty;

        var builder = new StringBuilder(trimmed.Length);
        var index = 0;
        while (index < trimmed.Length)
        {
            if (trimmed[index] is '(' or '（')
            {
                var end = FindMatchingBracket(trimmed, index);
                if (end > index)
                {
                    var group = trimmed[index..(end + 1)];
                    if (index == 0 || AliasVersionSuffix().IsMatch(group))
                        builder.Append(group);
                    index = end + 1;
                    continue;
                }
            }

            builder.Append(trimmed[index]);
            index++;
        }

        var cleared = WhitespaceRun().Replace(builder.ToString(), " ").Trim();
        return cleared.Length > 0 ? cleared : trimmed;
    }

    private static int FindMatchingBracket(string text, int start)
    {
        var depth = 0;
        for (var index = start; index < text.Length; index++)
        {
            if (text[index] is '(' or '（') depth++;
            else if (text[index] is ')' or '）')
            {
                depth--;
                if (depth == 0) return index;
            }
        }

        return -1;
    }

    private static bool ContainsAny(string? sourceId, params string[] markers)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return false;

        foreach (var marker in markers)
        {
            if (sourceId.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static readonly string[] BrowserMarkers =
    [
        "chrome", "msedge", "microsoftedge", "firefox", "brave", "opera", "vivaldi",
        "chromium", "qqbrowser", "360se", "sogouexplorer", "ucbrowser", "maxthon", "liebao"
    ];

    private static readonly string[] VideoAppMarkers =
    [
        "bilibili", "哔哩哔哩", "嗶哩嗶哩", "douyin", "抖音", "tiktok", "youtube",
        "iqiyi", "爱奇艺", "愛奇藝", "qqlive", "腾讯视频", "騰訊視頻", "youku", "优酷", "優酷",
        "mangotv", "mgtv", "netflix", "potplayer", "vlc", "mpv.exe", "mpc-hc", "mpc-be"
    ];

    /// <summary>去掉括号后剩下的连续空格。</summary>
    [GeneratedRegex(@"[ 　]{2,}")]
    private static partial Regex WhitespaceRun();

    /// <summary>QQ 来源的版本标记比旧规则多认一些写法：Ver.、TV size、试听、カラオケ等。</summary>
    [GeneratedRegex(
        @"现场|現場|伴奏|翻唱|混音|重制|重製|倍速|试听|試聽|カラオケ|\b(?:live|remix|cover|acoustic|instrumental|inst|karaoke|tv\s?size|tvsize|short|demo|remaster|ver|version)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AliasVersionSuffix();
}
