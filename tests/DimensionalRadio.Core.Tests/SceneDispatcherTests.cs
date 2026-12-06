using DimensionalRadio.Core.Context;
using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

/// <summary>调度决定了什么时候"不该动壁纸"，这些断言防的是那种一顿乱切的回归。</summary>
public class SceneDispatcherTests
{
    private static readonly SceneRequest Template = new(
        1,
        new MatchResult(new Work(1, "凉宫春日的忧郁", string.Empty, []), 1.0, MatchKind.Manual),
        null,
        true,
        true,
        0.7,
        TimeSpan.FromSeconds(20),
        DateTimeOffset.MinValue);

    [Fact]
    public void 暂停时不切()
    {
        using var database = new TestDatabase();
        var decision = new SceneDispatcher(database.Store).Decide(Template with { IsPlaying = false });

        Assert.False(decision.ShouldSwitch);
        Assert.Contains("没有播放", decision.Reason);
    }

    [Fact]
    public void 自动切换关掉时不切()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("凉宫春日的忧郁", string.Empty, []);
        store.CreateScene(workId, "校园日常", @"C:\scenes\daily.mp4", SceneResourceType.Video, isDefault: true);

        var decision = new SceneDispatcher(store).Decide(Template with
        {
            Match = new MatchResult(new Work(workId, "凉宫春日的忧郁", string.Empty, []), 1.0, MatchKind.Manual),
            AutoSwitchEnabled = false
        });

        Assert.False(decision.ShouldSwitch);
        Assert.False(decision.ShouldClose);
        Assert.Contains("自动切换", decision.Reason);
    }

    [Fact]
    public void 自动切换关掉时没场景也不关壁纸()
    {
        using var database = new TestDatabase();
        var decision = new SceneDispatcher(database.Store).Decide(Template with
        {
            AutoSwitchEnabled = false,
            Match = MatchResult.Unmatched
        });

        Assert.False(decision.ShouldSwitch);
        Assert.False(decision.ShouldClose);
        Assert.Contains("自动切换", decision.Reason);
    }

    [Fact]
    public void 置信度不够时不切()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("凉宫春日的忧郁", string.Empty, []);
        store.CreateScene(workId, "校园日常", @"C:\scenes\daily.mp4", SceneResourceType.Video, isDefault: true);

        var weak = Template with
        {
            Match = new MatchResult(new Work(workId, "凉宫春日的忧郁", string.Empty, []), 0.55, MatchKind.Exact)
        };

        var decision = new SceneDispatcher(store).Decide(weak);

        Assert.False(decision.ShouldSwitch);
        Assert.False(decision.ShouldClose);
        Assert.Contains("55%", decision.Reason);
    }

    [Fact]
    public void 没识别出来时关闭壁纸()
    {
        using var database = new TestDatabase();
        var decision = new SceneDispatcher(database.Store).Decide(Template with { Match = MatchResult.Unmatched });

        Assert.False(decision.ShouldSwitch);
        Assert.True(decision.ShouldClose);
        Assert.Null(decision.Target);
    }

    [Fact]
    public void 歌曲专属场景优先于作品默认场景()
    {
        using var database = new TestDatabase();
        var store = database.Store;

        var workId = store.CreateWork("凉宫春日的忧郁", string.Empty, []);
        store.CreateScene(workId, "校园日常", @"C:\scenes\daily.mp4", SceneResourceType.Video, isDefault: true);
        var live = store.CreateScene(workId, "学园祭 Live", @"C:\scenes\live.mp4", SceneResourceType.Video, isDefault: false);

        var track = store.AddTrack("God knows...", "平野绫", string.Empty);
        store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);
        store.SetSceneTracks(live, [track.Id]);

        var decision = new SceneDispatcher(store).Decide(Template with { TrackId = track.Id });

        Assert.True(decision.ShouldSwitch);
        Assert.Equal("学园祭 Live", decision.Target!.Name);
    }

    [Fact]
    public void 没有专属场景就走默认场景()
    {
        using var database = new TestDatabase();
        var store = database.Store;

        var workId = store.CreateWork("CLANNAD", string.Empty, []);
        store.CreateScene(workId, "樱花坡道", @"C:\scenes\sakura.mp4", SceneResourceType.Video, isDefault: true);

        var decision = new SceneDispatcher(store).Decide(Template with
        {
            Match = new MatchResult(new Work(workId, "CLANNAD", string.Empty, []), 1.0, MatchKind.Manual)
        });

        Assert.True(decision.ShouldSwitch);
        Assert.Equal("樱花坡道", decision.Target!.Name);
    }

    [Fact]
    public void 冷却期内不切()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("某作品", string.Empty, []);
        store.CreateScene(workId, "场景", @"C:\scenes\a.mp4", SceneResourceType.Video, isDefault: true);

        var request = Template with
        {
            Match = new MatchResult(new Work(workId, "某作品", string.Empty, []), 1.0, MatchKind.Manual),
            LastSwitchAt = DateTimeOffset.Now.AddSeconds(-5)
        };

        var decision = new SceneDispatcher(store).Decide(request);

        Assert.False(decision.ShouldSwitch);
        Assert.Contains("冷却", decision.Reason);
    }

    [Fact]
    public void 已经是这个场景就不重复切()
    {
        using var database = new TestDatabase();
        var store = database.Store;
        var workId = store.CreateWork("某作品", string.Empty, []);
        var sceneId = store.CreateScene(workId, "场景", @"C:\scenes\a.mp4", SceneResourceType.Video, isDefault: true);
        var scene = store.GetScene(sceneId)!;

        var request = Template with
        {
            Match = new MatchResult(new Work(workId, "某作品", string.Empty, []), 1.0, MatchKind.Manual),
            CurrentScene = scene
        };

        var decision = new SceneDispatcher(store).Decide(request);

        Assert.False(decision.ShouldSwitch);
    }
}
