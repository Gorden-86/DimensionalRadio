using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Tests;

/// <summary>进度是插值算出来的，算错的表现就是"进度条自己跑"或"一直不动"，这两种都得挡住。</summary>
public class PlaybackClockTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 16, 0, 0, TimeSpan.FromHours(8));

    private static PlaybackSnapshot Snapshot(
        double position, double duration, bool playing, DateTimeOffset reportedAt) => new()
    {
        HasSession = true,
        IsPlaying = playing,
        Title = "歌",
        PositionSeconds = position,
        DurationSeconds = duration,
        TimelineUpdatedAt = reportedAt
    };

    [Fact]
    public void 播放中会按上报时间往前推()
    {
        var snapshot = Snapshot(60, 240, playing: true, reportedAt: Now.AddSeconds(-10));

        Assert.Equal(70, PlaybackClock.EstimatePosition(snapshot, Now), 3);
    }

    [Fact]
    public void 暂停时停在原地()
    {
        var snapshot = Snapshot(60, 240, playing: false, reportedAt: Now.AddSeconds(-10));

        Assert.Equal(60, PlaybackClock.EstimatePosition(snapshot, Now), 3);
    }

    [Fact]
    public void 推过头会被总时长截住()
    {
        var snapshot = Snapshot(230, 240, playing: true, reportedAt: Now.AddSeconds(-30));

        Assert.Equal(240, PlaybackClock.EstimatePosition(snapshot, Now), 3);
        Assert.Equal(1, PlaybackClock.Fraction(snapshot, Now), 3);
    }

    [Fact]
    public void 上报时间太旧就不再往前推()
    {
        var snapshot = Snapshot(60, 240, playing: true, reportedAt: Now.AddHours(-2));

        Assert.Equal(60, PlaybackClock.EstimatePosition(snapshot, Now), 3);
    }

    [Fact]
    public void 没报时长时不显示进度()
    {
        var snapshot = Snapshot(0, 0, playing: true, reportedAt: Now);

        Assert.False(snapshot.DurationSeconds > 0);
        Assert.Equal(0, PlaybackClock.Fraction(snapshot, Now));
    }

    [Fact]
    public void 没有会话时是零()
    {
        Assert.Equal(0, PlaybackClock.EstimatePosition(PlaybackSnapshot.None, Now));
    }

    [Fact]
    public void 时长比播放位置还短时按未知处理()
    {
        // QQ 音乐实测：POWDER SNOW 报 EndTime 19.3 秒，位置却是 250 秒。
        Assert.Equal(0, PlaybackClock.SanitizeDuration(19.3, 250));
    }

    [Fact]
    public void 正常时长保留()
    {
        Assert.Equal(448, PlaybackClock.SanitizeDuration(448, 250), 3);
    }

    [Fact]
    public void 末尾几秒的误差不算时长错误()
    {
        Assert.Equal(448, PlaybackClock.SanitizeDuration(448, 450), 3);
    }

    [Fact]
    public void 进度比例按位置除以时长()
    {
        var snapshot = Snapshot(60, 240, playing: false, reportedAt: Now);

        Assert.Equal(0.25, PlaybackClock.Fraction(snapshot, Now), 3);
    }
}
