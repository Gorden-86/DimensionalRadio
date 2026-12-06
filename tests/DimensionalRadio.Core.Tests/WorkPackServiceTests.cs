using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

/// <summary>作品库分享口令的编码、解码往返与异常口令拦截。</summary>
public class WorkPackServiceTests
{
    [Fact]
    public void 作品口令导出后再解析能完整还原作品歌曲与场景()
    {
        using var db = new TestDatabase();
        var store = db.Store;
        var workId = store.CreateWork("葬送的芙莉莲", "葬送のフリーレン", ["Frieren"]);
        var track = store.AddTrack("勇者", "YOASOBI", "THE BOOK 3");
        store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);
        store.CreateScene(workId, "花田", "https://example.com/demo.mp4", SceneResourceType.Video, isDefault: true);

        var code = WorkPackService.ExportWorkShareCode(store, workId);

        var ok = WorkPackService.TryParseShareCode(code, out var manifest, out var error);

        Assert.True(ok, error);
        Assert.NotNull(manifest);
        var exportedWork = Assert.Single(manifest.Works);
        Assert.Equal("葬送的芙莉莲", exportedWork.Name);
        Assert.Single(exportedWork.Tracks);
        Assert.Equal("勇者", exportedWork.Tracks[0].Title);
        Assert.Single(exportedWork.Scenes);
        Assert.Equal("花田", exportedWork.Scenes[0].Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 空白口令静默返回失败且不报错(string? blank)
    {
        var ok = WorkPackService.TryParseShareCode(blank, out var manifest, out var error);

        Assert.False(ok);
        Assert.Null(manifest);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("不是合法口令")]
    [InlineData("DR1:%%%not-base64%%%")]
    public void 非法口令安全返回失败并给出原因(string badCode)
    {
        var ok = WorkPackService.TryParseShareCode(badCode, out var manifest, out var error);

        Assert.False(ok);
        Assert.Null(manifest);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}
