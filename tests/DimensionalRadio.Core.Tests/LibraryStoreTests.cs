using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

public class LibraryStoreTests
{
    [Fact]
    public void 同一首歌反复入库只留一行()
    {
        using var database = new TestDatabase();
        var store = database.Store;

        var first = store.AddTrack("God knows...", "平野綾", "专辑");
        var second = store.AddTrack("God knows", "平野绫", "另一张专辑");

        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void 一个作品只能有一个默认场景()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("某作品", string.Empty, []);

        var first = store.CreateScene(workId, "甲", string.Empty, SceneResourceType.Video, isDefault: true);
        var second = store.CreateScene(workId, "乙", string.Empty, SceneResourceType.Video, isDefault: true);

        var defaultScene = store.GetDefaultScene(workId);

        Assert.Equal(second, defaultScene!.Id);
        Assert.False(store.GetScene(first)!.IsDefault);
    }

    [Fact]
    public void 删除作品会带走它的场景()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("某作品", string.Empty, []);
        store.CreateScene(workId, "场景", string.Empty, SceneResourceType.Video, isDefault: true);

        store.DeleteWork(workId);

        Assert.Empty(store.GetScenes(workId));
    }

    [Fact]
    public void 一首歌只属于一个作品()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var first = store.CreateWork("甲作品", string.Empty, []);
        var second = store.CreateWork("乙作品", string.Empty, []);
        var track = store.AddTrack("某首歌", "某人", string.Empty);

        store.LinkTrackToWork(track.Id, first, 1.0, manual: true);
        store.LinkTrackToWork(track.Id, second, 1.0, manual: true);

        var relation = store.FindKnownRelation(
            SongTitleNormalizer.Key("某首歌"), SongTitleNormalizer.ArtistKey("某人"));

        Assert.Equal(second, relation!.Value.Work.Id);
    }

    [Fact]
    public void 同一首歌重复播放只留最近一条()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var track = store.AddTrack("某首歌", "某人", string.Empty);

        store.RecordPlay(track.Id, null, null);
        store.RecordPlay(track.Id, null, null);

        Assert.Single(store.GetRecentPlays());
    }

    [Fact]
    public void 场景关联能读出它包含的歌()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("某作品", string.Empty, []);
        var sceneId = store.CreateScene(workId, "场景", string.Empty, SceneResourceType.Web, isDefault: true);
        var track = store.AddTrack("某首歌", "某人", string.Empty);

        store.SetSceneTracks(sceneId, [track.Id]);
        var tracks = store.GetSceneTracks(sceneId);

        Assert.Single(tracks);
        Assert.Equal("某首歌", tracks[0].Title);
        Assert.Equal(SceneResourceType.Web, store.GetScene(sceneId)!.ResourceType);
    }

    [Fact]
    public void 作品别名能存能读()
    {
        using var database = new TestDatabase();
        var store = database.Store;

        var workId = store.CreateWork("凉宫春日的忧郁", "涼宮ハルヒの憂鬱", ["春日", "Haruhi"]);
        var work = store.GetWork(workId)!;

        Assert.Equal("涼宮ハルヒの憂鬱", work.OriginalName);
        Assert.Contains("Haruhi", work.Aliases);
    }

    [Fact]
    public void 演示数据有完整的识别链路()
    {
        using var database = new TestDatabase(seed: true);
        var store = database.Store;

        var relation = store.FindKnownRelation(SongTitleNormalizer.Key("God knows..."), SongTitleNormalizer.ArtistKey("平野绫"));

        Assert.NotNull(relation);
        Assert.Equal(1.0, relation!.Value.Confidence);

        var track = store.AddTrack("God knows...", "平野绫", string.Empty);
        var scene = store.GetSceneForTrack(track.Id);

        Assert.Equal("学园祭 Live", scene?.Name);
    }
}
