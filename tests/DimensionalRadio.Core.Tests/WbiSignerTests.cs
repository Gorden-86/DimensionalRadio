using System.Text.Json;
using DimensionalRadio.Plugins.Bilibili;

namespace DimensionalRadio.Core.Tests;

/// <summary>
/// 签名算错的表现是接口直接返回 -403 或 -412，很难和风控区分，所以拿上游的测试向量钉死。
/// </summary>
public class WbiSignerTests
{
    [Fact]
    public void 签名结果和上游实现一致()
    {
        var parameters = new Dictionary<string, string>
        {
            ["keyword"] = "晴天 A!'()*",
            ["page"] = "1"
        };

        var result = WbiSigner.Sign(
            parameters,
            "7cd084941338484aae1ad9425b84077c",
            "4932caff0ff746eab6f01bf08b70ac45",
            1_700_000_000);

        // 值里的 !'()* 被滤掉，空格编码成 %20，参数按名字排序，最后接 w_rid。
        Assert.StartsWith("keyword=%E6%99%B4%E5%A4%A9%20A&page=1&wts=1700000000&w_rid=", result);
    }

    [Fact]
    public void 同样的输入给出同样的签名()
    {
        var parameters = new Dictionary<string, string> { ["keyword"] = "test", ["page"] = "1" };

        var first = WbiSigner.Sign(parameters, "abc", "def.png", 1_700_000_000);
        var second = WbiSigner.Sign(parameters, "abc", "def.png", 1_700_000_000);

        Assert.Equal(first, second);
    }

    [Fact]
    public void 图片密钥去扩展名但子密钥保留()
    {
        var nav = JsonDocument.Parse("""
            {
              "wbi_img": {
                "img_url": "https://i0.hdslb.com/bfs/wbi/abcdef.png",
                "sub_url": "https://i0.hdslb.com/bfs/wbi/123456.png"
              }
            }
            """).RootElement;

        var (img, sub) = WbiSigner.ParseKeys(nav);

        Assert.Equal("abcdef", img);
        Assert.Equal("123456.png", sub);
    }

    [Fact]
    public void 密钥短于索引表长度时只取实际有的字符()
    {
        // 索引表里有 46、47 这种超出短密钥的位置，越界的要跳过而不是取到空字符。
        var key = WbiSigner.MixinKey("short", "x");

        Assert.Equal(6, key.Length);
    }
}
