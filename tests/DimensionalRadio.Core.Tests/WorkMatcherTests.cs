using DimensionalRadio.Core.Context;
using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

public class WorkMatcherTests
{
    private static TrackIdentity Track(string title, string artist) => new(
        title, artist, string.Empty, "test", "测试",
        SongTitleNormalizer.Key(title), SongTitleNormalizer.ArtistKey(artist));

    [Fact]
    public void 手动关联优先于一切()
    {
        using var database = new TestDatabase();
        var workId = database.Store.CreateWork("凉宫春日的忧郁", string.Empty, []);
        var track = database.Store.AddTrack("God knows...", "平野绫", string.Empty);
        database.Store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);

        var result = new WorkMatcher(database.Store).Match(Track("God knows...", "平野绫"));

        Assert.Equal(MatchKind.Manual, result.Kind);
        Assert.Equal(1.0, result.Confidence);
    }

    [Fact]
    public void 繁体歌手名也能命中同一首歌()
    {
        using var database = new TestDatabase();
        var workId = database.Store.CreateWork("凉宫春日的忧郁", string.Empty, []);
        var track = database.Store.AddTrack("God knows...", "平野綾", string.Empty);
        database.Store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);

        var result = new WorkMatcher(database.Store).Match(Track("God knows...", "平野绫"));

        Assert.True(result.Matched);
        Assert.Equal(1.0, result.Confidence);
    }

    [Fact]
    public void 同名不同歌手只算疑似()
    {
        using var database = new TestDatabase();
        var workId = database.Store.CreateWork("某作品", string.Empty, []);
        var track = database.Store.AddTrack("God knows...", "别人", string.Empty);
        database.Store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);

        var result = new WorkMatcher(database.Store).Match(Track("God knows...", "平野绫"));

        Assert.True(result.Matched);
        Assert.Equal(0.55, result.Confidence);
    }

    [Fact]
    public void 歌曲别名能兜住另一种写法()
    {
        using var database = new TestDatabase();
        var workId = database.Store.CreateWork("凉宫春日的忧郁", string.Empty, []);
        var track = database.Store.AddTrack("God knows...", "平野绫", string.Empty);
        database.Store.LinkTrackToWork(track.Id, workId, 1.0, manual: false);
        database.Store.SetTrackAliases(track.Id, ["神知道"]);

        var result = new WorkMatcher(database.Store).Match(Track("神知道", "平野绫"));

        Assert.True(result.Matched);
        Assert.Equal(MatchKind.Alias, result.Kind);
    }

    [Fact]
    public void 库里没有的歌老实返回未识别()
    {
        using var database = new TestDatabase();

        var result = new WorkMatcher(database.Store).Match(Track("完全没听过的歌", "谁"));

        Assert.False(result.Matched);
        Assert.Equal(MatchKind.None, result.Kind);
    }
}
