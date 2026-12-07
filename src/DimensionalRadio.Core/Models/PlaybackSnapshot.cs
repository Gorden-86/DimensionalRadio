namespace DimensionalRadio.Core.Models;

/// <summary>
/// 系统媒体会话此刻的状态。没有会话时 <see cref="HasSession"/> 为 false，其余字段都是空值。
/// 播放器给什么就是什么，缺失的封面、专辑一律按空处理，不做猜测。
/// </summary>
public sealed record PlaybackSnapshot
{
    public bool HasSession { get; init; }

    /// <summary>播放器报告的播放状态；有的播放器只发暂停态事件，不代表真的停了。</summary>
    public bool IsPlaying { get; init; }

    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;

    /// <summary>播放器身份，来自 SMTC 的 SourceAppUserModelId。</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>给界面看的播放器名字，取不出时退回进程名。</summary>
    public string SourceName { get; init; } = string.Empty;

    /// <summary>封面原始字节，通常是 PNG/JPEG。</summary>
    public byte[]? Artwork { get; init; }

    /// <summary>播放位置（秒），已经减掉播放器报的起点。播放器不报时间轴时是 0。</summary>
    public double PositionSeconds { get; init; }

    /// <summary>总时长（秒）。0 表示这个播放器没报，界面就不显示进度。</summary>
    public double DurationSeconds { get; init; }

    /// <summary>
    /// 内存读取补出来的干净曲名/歌手/专辑（网易云客户端的站内标准名），没有补充就是 null。
    /// 只用于搜索歌词这类匹配场景，界面展示仍然用上面的原文。
    /// </summary>
    public string? CanonicalTitle { get; init; }
    public string? CanonicalArtist { get; init; }
    public string? CanonicalAlbum { get; init; }

    /// <summary>
    /// Apple 原名还原器查曲库时锁定的那首歌的曲库 ID（Apple Music 播放时才有）。
    /// 歌词插件拿它直查曲库，省掉按名字搜、也不会撞上翻唱。
    /// </summary>
    public string? AppleSongId { get; init; }

    /// <summary>网易云内存读到的真实歌曲 ID，供网易云歌词源直拉歌词接口。</summary>
    public string? NetEaseSongId { get; init; }

    /// <summary>内存元数据里带出的高清封面原图地址（如网易云 p1.music.126.net）。</summary>
    public string? CoverUrl { get; init; }

    /// <summary>
    /// 播放器上报上面那个位置时的系统时间。播放器不是每秒都发事件，
    /// 界面要靠它把位置往前推，否则进度条会一直停在原地。
    /// </summary>
    public DateTimeOffset TimelineUpdatedAt { get; init; }

    public static PlaybackSnapshot None { get; } = new();
}

/// <summary>
/// 一首歌的身份：界面展示用的原文，加上匹配用的规范化形式。
/// 两者分开存，是为了不把清洗后的怪名字显示给用户。
/// </summary>
public sealed record TrackIdentity(
    string Title,
    string Artist,
    string Album,
    string SourceId,
    string SourceName,
    string NormalizedTitle,
    string NormalizedArtist)
{
    /// <summary>判断是不是同一首歌，只看标题和主歌手。</summary>
    public bool SameAs(TrackIdentity? other) =>
        other is not null &&
        string.Equals(NormalizedTitle, other.NormalizedTitle, StringComparison.Ordinal) &&
        string.Equals(NormalizedArtist, other.NormalizedArtist, StringComparison.Ordinal);
}
