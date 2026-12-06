namespace DimensionalRadio.Core.Models;

/// <summary>
/// 播放位置的推算。
///
/// 播放器只在切歌、暂停、拖动这类时刻上报时间轴，播放过程中不会每秒发事件。
/// 界面要显示连续进度，就得拿"上报时的位置 + 距上报过了多久"往前算。纯计算，放这里方便测试。
/// </summary>
public static class PlaybackClock
{
    /// <summary>上报时间超过这么久就当数据陈旧，不再往前推 —— 免得暂停后进度条自己爬到结尾。</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>位置比时长最多能超出这么多秒，再多就认定时长是错的（末尾几秒的误差要容忍）。</summary>
    private const double DurationToleranceSeconds = 5;

    /// <summary>
    /// 判断播放器报的时长能不能用。
    ///
    /// 实测 QQ 音乐有些曲目会把 EndTime 报成十几秒（POWDER SNOW Live 版报的是 19.3 秒），
    /// 播放位置却已经四分钟。这种时长拿去做进度条会把位置夹成 0:19 —— 宁可当作"没有时长"，
    /// 界面不显示进度条，也不要显示一个假的。
    /// </summary>
    public static double SanitizeDuration(double duration, double position)
    {
        if (duration <= 0) return 0;

        return position <= duration + DurationToleranceSeconds ? duration : 0;
    }

    /// <summary>估算此刻的播放位置（秒），结果会被夹在 0 到总时长之间。</summary>
    public static double EstimatePosition(PlaybackSnapshot playback, DateTimeOffset now)
    {
        if (!playback.HasSession || playback.DurationSeconds <= 0) return 0;

        var position = playback.PositionSeconds;

        if (playback.IsPlaying && playback.TimelineUpdatedAt != DateTimeOffset.MinValue)
        {
            var since = now - playback.TimelineUpdatedAt;
            if (since >= TimeSpan.Zero && since < StaleAfter) position += since.TotalSeconds;
        }

        return Math.Clamp(position, 0, playback.DurationSeconds);
    }

    /// <summary>进度比例 0~1。播放器没报时长时返回 0，界面据此不显示进度。</summary>
    public static double Fraction(PlaybackSnapshot playback, DateTimeOffset now)
    {
        if (playback.DurationSeconds <= 0) return 0;

        return Math.Clamp(EstimatePosition(playback, now) / playback.DurationSeconds, 0, 1);
    }
}
