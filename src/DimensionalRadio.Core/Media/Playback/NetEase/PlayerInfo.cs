namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 从网易云客户端内存读到的播放状态。只需要进度和时长 ——
/// 歌名、歌手、封面由 SMTC 提供，这里读到的元数据只用来确认"内存里的这首"确实是 SMTC 报的那首。
/// </summary>
public readonly record struct PlayerInfo
{
    /// <summary>网易云 song id，用来在客户端的播放列表文件里查这首歌的标题。</summary>
    public required string Identity { get; init; }

    public required string Title { get; init; }
    public required string Artists { get; init; }
    public required string Album { get; init; }
    public required string Cover { get; init; }

    /// <summary>播放位置（秒）。</summary>
    public required double Schedule { get; init; }

    /// <summary>总时长（秒）。</summary>
    public required double Duration { get; init; }

    public required bool Pause { get; init; }
}
