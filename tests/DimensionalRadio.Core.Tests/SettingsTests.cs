using System.Text.Json;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Tests;

/// <summary>配置模型深拷贝隔离、插件键值读写与 JSON 序列化往返一致性。</summary>
public class SettingsTests
{
    [Fact]
    public void 克隆配置会深拷贝字典避免互相污染()
    {
        var original = new RadioSettings
        {
            ColorScheme = "theme:sakura",
            FollowCoverAccent = true,
            NowPlayingSpectrumFollowCover = false,
            TelemetryEnabled = false,
            OnboardingCompleted = true
        };
        original.Hotkeys["play_pause"] = "Ctrl+Alt+P";
        original.SetPluginValue("media-card", "theme", "跟随程序主题");

        var copy = original.Clone();
        copy.Hotkeys["play_pause"] = "Ctrl+Alt+Space";
        copy.SetPluginValue("media-card", "theme", "浅色");

        Assert.Equal("Ctrl+Alt+P", original.Hotkeys["play_pause"]);
        Assert.Equal("跟随程序主题", original.GetPluginValue("media-card", "theme", "深色"));
        Assert.Equal("theme:sakura", copy.ColorScheme);
        Assert.True(copy.FollowCoverAccent);
        Assert.False(copy.NowPlayingSpectrumFollowCover);
        Assert.False(copy.TelemetryEnabled);
        Assert.True(copy.OnboardingCompleted);
    }

    [Fact]
    public void 插件键值读取忽略大小写且缺省回退默认值()
    {
        var settings = new RadioSettings();
        settings.SetPluginValue("Spectrum", "ColorMode", "跟随程序配色");

        Assert.Equal("跟随程序配色", settings.GetPluginValue("spectrum", "colormode", "默认"));
        Assert.Equal("默认", settings.GetPluginValue("spectrum", "nonexistent", "默认"));
    }

    [Fact]
    public void 序列化与反序列化完整保留核心开关()
    {
        var original = new RadioSettings
        {
            ColorScheme = "Light",
            FollowCoverAccent = true,
            NowPlayingSpectrumFollowCover = false,
            TrackToastEnabled = true,
            TrackToastDurationSeconds = 6.0,
            IgnoreBrowserSmtc = true,
            TelemetryEnabled = false
        };

        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<RadioSettings>(json);

        Assert.NotNull(restored);
        Assert.Equal("Light", restored.ColorScheme);
        Assert.True(restored.FollowCoverAccent);
        Assert.False(restored.NowPlayingSpectrumFollowCover);
        Assert.Equal(6.0, restored.TrackToastDurationSeconds);
        Assert.False(restored.TelemetryEnabled);
    }
}
