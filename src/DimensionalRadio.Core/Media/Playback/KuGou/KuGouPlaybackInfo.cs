using System.Globalization;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 一次酷狗内存读取的结果。Identity 用标题 + 歌手 + 时长拼出来，
/// 是为了让"同名同歌手的另一个版本"在双读校验里能被区分开。
/// </summary>
internal sealed record KuGouPlaybackInfo(
    string Title,
    string Artist,
    double Position,
    double Duration,
    bool IsPlaying,
    bool UsesSessionMetadata = false)
{
    internal string Identity => string.Join('\u001f',
        Title.Trim().ToUpperInvariant(),
        Artist.Trim().ToUpperInvariant(),
        Duration.ToString("R", CultureInfo.InvariantCulture));
}
