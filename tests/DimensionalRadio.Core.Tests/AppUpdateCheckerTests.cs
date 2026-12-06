using DimensionalRadio.Core;

namespace DimensionalRadio.Core.Tests;

/// <summary>版本比对与安装包 SHA-256 校验解析测试。</summary>
public class AppUpdateCheckerTests
{
    [Theory]
    [InlineData("1.0.0", "1.0.1", true)]
    [InlineData("1.0.0", "v1.1.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.2.0", "1.1.9", false)]
    public void 语义版本比对准确判断是否有新版(string current, string latest, bool expected)
    {
        Assert.Equal(expected, AppUpdateChecker.IsNewerVersion(current, latest));
    }

    [Fact]
    public void 能从GitHub原生Digest提取标准SHA256()
    {
        var hash = "ed2074f7ad1dde61012b7ba10d4089deb0c9dd2773a52e399da935bef2fa54b8";
        Assert.Equal(hash, AppUpdateChecker.ExtractSha256FromDigest($"sha256:{hash.ToUpperInvariant()}"));
        Assert.Null(AppUpdateChecker.ExtractSha256FromDigest("sha256:not-a-valid-hash"));
    }

    [Fact]
    public void 能从SHA256SUMS文本中按文件名匹配校验码()
    {
        var exeHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var zipHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var content = $"""
            {exeHash}  DimensionalRadio-Setup-v1.0.0.exe
            {zipHash}  *DimensionalRadio-v1.0.0-win-x64.zip
            """;

        Assert.Equal(exeHash, AppUpdateChecker.ParseSha256FromChecksumFile(content, "DimensionalRadio-Setup-v1.0.0.exe"));
        Assert.Equal(zipHash, AppUpdateChecker.ParseSha256FromChecksumFile(content, "DimensionalRadio-v1.0.0-win-x64.zip"));
        Assert.Null(AppUpdateChecker.ParseSha256FromChecksumFile(content, "other.exe"));
    }
}
