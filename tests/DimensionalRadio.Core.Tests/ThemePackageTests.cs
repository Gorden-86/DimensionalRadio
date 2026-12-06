using DimensionalRadio.Core.Themes;

namespace DimensionalRadio.Core.Tests;

/// <summary>样式包清单解析、preview 缩略图回退、纯配色与完整主题自动区分及路径越界防护。</summary>
public sealed class ThemePackageTests : IDisposable
{
    private readonly string _tempRoot;

    public ThemePackageTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "dimradio-theme-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void 纯配色样式包判定为非完整主题且无预览图()
    {
        var dir = CreateThemeDir("pure-teal", """
        {
          "name": "暗夜深青",
          "version": "1.0.0",
          "author": "Tester",
          "colors": {
            "BgBrush": "#0D1313",
            "AccentBrush": "#5FD3C8"
          }
        }
        """);

        var pkg = ThemePackageLoader.Load(dir);

        Assert.NotNull(pkg);
        Assert.Equal("pure-teal", pkg.Id);
        Assert.Equal("暗夜深青", pkg.Name);
        Assert.False(pkg.IsRichTheme);
        Assert.Null(pkg.BackgroundPath);
        Assert.Null(pkg.EffectivePreviewPath);
        Assert.Empty(pkg.Icons);
    }

    [Fact]
    public void 带背景图与自定义图标判定为完整主题且预览图默认回退背景图()
    {
        var dir = CreateThemeDir("rich-sakura", """
        {
          "name": "暮光樱粉",
          "version": "1.2.0",
          "author": "Tester",
          "background": "bg.jpg",
          "icons": {
            "home": "icons/home.png",
            "settings": "icons/missing.png"
          },
          "colors": {
            "AccentBrush": "#F48FB1"
          }
        }
        """);
        File.WriteAllBytes(Path.Combine(dir, "bg.jpg"), [1, 2, 3]);
        Directory.CreateDirectory(Path.Combine(dir, "icons"));
        File.WriteAllBytes(Path.Combine(dir, "icons", "home.png"), [4, 5, 6]);

        var pkg = ThemePackageLoader.Load(dir);

        Assert.NotNull(pkg);
        Assert.True(pkg.IsRichTheme);
        Assert.Equal(Path.Combine(dir, "bg.jpg"), pkg.BackgroundPath);
        Assert.Equal(pkg.BackgroundPath, pkg.EffectivePreviewPath);
        Assert.Single(pkg.Icons);
        Assert.True(pkg.Icons.ContainsKey("home"));
    }

    [Fact]
    public void 单独声明预览图时优先使用预览图()
    {
        var dir = CreateThemeDir("with-preview", """
        {
          "name": "双图主题",
          "background": "bg.jpg",
          "preview": "thumb.jpg"
        }
        """);
        File.WriteAllBytes(Path.Combine(dir, "bg.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(dir, "thumb.jpg"), [2]);

        var pkg = ThemePackageLoader.Load(dir);

        Assert.NotNull(pkg);
        Assert.Equal(Path.Combine(dir, "thumb.jpg"), pkg.EffectivePreviewPath);
    }

    [Fact]
    public void 越界相对路径会被忽略不会逃出样式包目录()
    {
        var outsideFile = Path.Combine(_tempRoot, "secret.png");
        File.WriteAllBytes(outsideFile, [9, 9, 9]);

        var dir = CreateThemeDir("evil-theme", """
        {
          "name": "越界测试",
          "background": "../secret.png",
          "preview": "../secret.png",
          "icons": {
            "home": "../secret.png"
          }
        }
        """);

        var pkg = ThemePackageLoader.Load(dir);

        Assert.NotNull(pkg);
        Assert.False(pkg.IsRichTheme);
        Assert.Null(pkg.BackgroundPath);
        Assert.Null(pkg.PreviewPath);
        Assert.Empty(pkg.Icons);
    }

    [Fact]
    public void 损坏的清单返回空而不是抛异常()
    {
        var dir = CreateThemeDir("broken", "{ not valid json");

        Assert.Null(ThemePackageLoader.Load(dir));
    }

    private string CreateThemeDir(string id, string manifestJson)
    {
        var dir = Path.Combine(_tempRoot, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ThemePackageLoader.ManifestName), manifestJson);
        return dir;
    }
}
