using DimensionalRadio.Core;
using Xunit;

namespace DimensionalRadio.Core.Tests;

public sealed class DataVersionGuardTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"dimradio-guard-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void FreshInstall_WritesVersionAndDoesNotRestart()
    {
        var restarted = DataVersionGuard.ResetIfLegacy(_tempRoot, "1.0.0");

        Assert.False(restarted);
        Assert.Equal("1.0.0", File.ReadAllText(Path.Combine(_tempRoot, AppPaths.DataVersionFileName)));
    }

    [Fact]
    public void LegacyWithoutVersionFile_ClearsAllDataAndRequestsRestart()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "plugins", "old-plugin"));
        File.WriteAllText(Path.Combine(_tempRoot, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(_tempRoot, "radio.db"), "legacy");
        File.WriteAllText(Path.Combine(_tempRoot, "plugins", "old-plugin", "plugin.dll"), "bin");

        var restarted = DataVersionGuard.ResetIfLegacy(_tempRoot, "1.0.0");

        Assert.True(restarted);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "settings.json")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "radio.db")));
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "plugins")));
        Assert.Equal("1.0.0", File.ReadAllText(Path.Combine(_tempRoot, AppPaths.DataVersionFileName)));

        // 重启后的第二次检查应直接放行，不会陷入死循环
        Assert.False(DataVersionGuard.ResetIfLegacy(_tempRoot, "1.0.0"));
    }

    [Fact]
    public void LegacyBelow100_ClearsAllDataAndRequestsRestart()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, AppPaths.DataVersionFileName), "0.9.8");
        File.WriteAllText(Path.Combine(_tempRoot, "settings.json"), "{}");

        var restarted = DataVersionGuard.ResetIfLegacy(_tempRoot, "1.0.0");

        Assert.True(restarted);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "settings.json")));
        Assert.Equal("1.0.0", File.ReadAllText(Path.Combine(_tempRoot, AppPaths.DataVersionFileName)));
    }

    [Fact]
    public void CompatibleVersion_PreservesDataAndUpdatesMarkerOnUpgrade()
    {
        Directory.CreateDirectory(_tempRoot);
        File.WriteAllText(Path.Combine(_tempRoot, AppPaths.DataVersionFileName), "1.0.0");
        File.WriteAllText(Path.Combine(_tempRoot, "settings.json"), "{\"keep\":true}");

        var restarted = DataVersionGuard.ResetIfLegacy(_tempRoot, "1.1.0");

        Assert.False(restarted);
        Assert.True(File.Exists(Path.Combine(_tempRoot, "settings.json")));
        Assert.Equal("1.1.0", File.ReadAllText(Path.Combine(_tempRoot, AppPaths.DataVersionFileName)));
    }
}
