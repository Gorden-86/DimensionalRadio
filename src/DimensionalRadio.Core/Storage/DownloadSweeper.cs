using DimensionalRadio.Core;

namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 清掉下载目录里吃灰的视频。判定：三天内既没被摆上桌面、文件本身也没动过，
/// 又不是任何场景绑定的壁纸，才删。只认视频后缀，别的文件一律不碰。
/// </summary>
public static class DownloadSweeper
{
    private static readonly string[] VideoExtensions = [".mp4", ".flv", ".mkv", ".webm", ".mov"];

    /// <returns>删掉的文件数。</returns>
    public static int Clean(string directory, IReadOnlyCollection<string> boundPaths,
        IReadOnlyDictionary<string, DateTime> lastPlayed, TimeSpan age)
    {
        if (!Directory.Exists(directory)) return 0;

        var keep = boundPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cutoff = DateTime.UtcNow - age;
        var deleted = 0;

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (!VideoExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;

            var fullPath = Path.GetFullPath(file);
            if (keep.Contains(fullPath)) continue;

            // "最后一次用"取下载落盘和最近一次播放里更晚的那个：刚下完还没轮到播的不算吃灰。
            var lastUse = File.GetLastWriteTimeUtc(fullPath);
            if (lastPlayed.TryGetValue(fullPath, out var playedAt) && playedAt.ToUniversalTime() > lastUse)
                lastUse = playedAt.ToUniversalTime();
            if (lastUse > cutoff) continue;

            try
            {
                File.Delete(fullPath);
                deleted++;
                RadioLog.Info($"清掉了没人用的下载视频：{Path.GetFileName(file)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 还被播着/占着就先留，下次启动再试。
                RadioLog.Warn($"视频没删成：{Path.GetFileName(file)}", exception);
            }
        }

        return deleted;
    }
}
