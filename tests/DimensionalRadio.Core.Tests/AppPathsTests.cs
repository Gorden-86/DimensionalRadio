using DimensionalRadio.Core;

namespace DimensionalRadio.Core.Tests;

/// <summary>安装包里的路径校验。防的是"同级兄弟目录"那种前缀一模一样、其实已经跑到外面去的情况。</summary>
public class AppPathsTests
{
    [Theory]
    [InlineData(@"C:\data\plugins", @"C:\data\plugins\bilibili.dll", true)]
    [InlineData(@"C:\data\plugins", @"C:\data\plugins\sub\cover.png", true)]
    [InlineData(@"C:\data\plugins", @"C:\data\plugins-evil\x.dll", false)]
    [InlineData(@"C:\data\plugins", @"C:\data\plugins\..\evil\x.dll", false)]
    [InlineData(@"C:\data\plugins", @"C:\data\x.dll", false)]
    public void 只认真正在目录里的路径(string root, string target, bool expected)
    {
        Assert.Equal(expected, AppPaths.IsInside(root, target));
    }

    [Theory]
    [InlineData("..", "fallback")]
    [InlineData(".", "fallback")]
    [InlineData("../evil", "evil")]
    [InlineData("teal", "teal")]
    public void 名字只留安全的字符(string value, string expected)
    {
        Assert.Equal(expected, AppPaths.SanitizeName(value, "fallback"));
    }
}
