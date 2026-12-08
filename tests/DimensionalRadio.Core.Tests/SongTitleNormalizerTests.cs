using DimensionalRadio.Core.Media;

namespace DimensionalRadio.Core.Tests;

/// <summary>清洗规则是匹配的地基，改这里之前先想清楚会不会让老用户的库全部失配。</summary>
public class SongTitleNormalizerTests
{
    [Fact]
    public void 尾部标点不影响匹配()
    {
        Assert.Equal(SongTitleNormalizer.Key("God knows"), SongTitleNormalizer.Key("God knows..."));
    }

    [Fact]
    public void 译名括号会被去掉()
    {
        Assert.Equal("godknows", SongTitleNormalizer.Key("God knows...(凉宫春日的忧郁)"));
    }

    [Fact]
    public void 版本信息不能被当成译名删掉()
    {
        var studio = SongTitleNormalizer.Key("God knows...");
        var live = SongTitleNormalizer.Key("God knows...（现场版）");

        Assert.NotEqual(studio, live);
    }

    [Fact]
    public void 括号外的feat标记会去掉()
    {
        Assert.Equal(SongTitleNormalizer.Key("ハレ晴レユカイ"), SongTitleNormalizer.Key("ハレ晴レユカイ feat. 茅原実里"));
    }

    [Fact]
    public void 全角字母会转成半角()
    {
        Assert.Equal(SongTitleNormalizer.Key("hare hare"), SongTitleNormalizer.Key("ｈａｒｅ　ｈａｒｅ"));
    }

    [Fact]
    public void 繁体和简体写法的歌手是同一个()
    {
        Assert.Equal(SongTitleNormalizer.ArtistKey("平野綾"), SongTitleNormalizer.ArtistKey("平野绫"));
    }

    [Fact]
    public void 合唱取第一个歌手()
    {
        Assert.Equal("平野绫", SongTitleNormalizer.ArtistKey("平野綾/茅原実里"));
    }

    [Fact]
    public void 歌手分隔符能拆开()
    {
        var artists = SongTitleNormalizer.SplitArtists("平野綾 / 茅原実里 & 後藤邑子");

        Assert.Equal(3, artists.Count);
        Assert.Equal("平野綾", artists[0]);
    }

    [Fact]
    public void 英文副标题与括号内feat归一化为同一首歌()
    {
        var a = SongTitleNormalizer.Key("チェリーポップ (Cherry Pop)");
        var b = SongTitleNormalizer.Key("チェリーポップ(feat. 初音ミク)");
        var c = SongTitleNormalizer.Key("チェリーポップ (Cherry Pop) (feat. 初音ミク)");

        Assert.Equal("チェリーポップ", a);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
    }

    [Fact]
    public void 歌手括号读音别名归一化为同一歌手()
    {
        Assert.Equal(
            SongTitleNormalizer.ArtistKey("DECO*27 (デコ・ニーナ)"),
            SongTitleNormalizer.ArtistKey("DECO*27"));
    }

    [Fact]
    public void 空标题不会炸()
    {
        Assert.Equal(string.Empty, SongTitleNormalizer.Key(null));
        Assert.Equal(string.Empty, SongTitleNormalizer.ArtistKey("   "));
    }
}
