using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 一次补充读取拿到的进度。读不到就是 null，调用方继续用 SMTC 的值。
///
/// Canonical 三件套是顺手读到的干净元数据（网易云的站内标准名），只有拿得到就带上 ——
/// 用来搜歌词比 SMTC 原文准。没有就是 null，不硬凑。
/// </summary>
public sealed record TrackProgress(double PositionSeconds, double DurationSeconds, bool IsPlaying,
    string? CanonicalTitle = null, string? CanonicalArtist = null, string? CanonicalAlbum = null,
    string? NetEaseSongId = null, string? CoverUrl = null);

/// <summary>
/// 播放进度的补充来源。
///
/// SMTC 是主通道：谁在播、歌名、歌手、封面、播放状态都从那里来。但有些客户端经由 SMTC 上报的时间轴不准，
/// 或者干脆不报，这时候才用这里的读取器补一下进度。
///
/// 读取失败是常态（客户端没开、版本对不上、被安全软件拦），实现必须老实返回 null，
/// 不能抛异常、不能编造数值 —— 补不上就是 SMTC 的原值，界面照样能用。
/// </summary>
public interface IPlaybackSupplement
{
    /// <summary>这个补充器管不管当前这个播放器。参数是 SMTC 的 SourceAppUserModelId。</summary>
    bool Matches(string sourceId);

    /// <summary>按 SMTC 当前这一首去读进度；读不到返回 null。</summary>
    TrackProgress? TryRead(PlaybackSnapshot smtc);
}
