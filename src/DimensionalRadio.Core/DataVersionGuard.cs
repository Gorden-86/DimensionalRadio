namespace DimensionalRadio.Core;

/// <summary>
/// 1.0.0 正式版数据结构守卫。
/// 检测到数据目录里残留 1.0.0 以前（无版本标记或版本低于 1.0.0）的旧数据时，
/// 在任何数据库或插件加载之前整目录清空，并通知宿主重新启动。
/// </summary>
public static class DataVersionGuard
{
    public static readonly Version MinimumCompatibleVersion = new(1, 0, 0);

    /// <summary>
    /// 检查数据目录版本。返回 true 表示已清空旧数据，调用方应立刻重启进程。
    /// </summary>
    public static bool ResetIfLegacy(string rootDirectory, string currentVersion)
    {
        var current = ParseVersion(currentVersion) ?? MinimumCompatibleVersion;
        var versionText = current.ToString(3);
        var versionFile = Path.Combine(rootDirectory, AppPaths.DataVersionFileName);

        // 全新安装（目录不存在或为空）：直接写版本标记，无需重置和重启。
        if (!Directory.Exists(rootDirectory) || !Directory.EnumerateFileSystemEntries(rootDirectory).Any())
        {
            Directory.CreateDirectory(rootDirectory);
            File.WriteAllText(versionFile, versionText);
            return false;
        }

        // 已有数据目录：存在 >= 1.0.0 的版本标记则视为兼容数据，直接放行。
        if (File.Exists(versionFile))
        {
            var stored = ParseVersion(TryReadText(versionFile));
            if (stored is not null && stored >= MinimumCompatibleVersion)
            {
                if (current > stored)
                {
                    File.WriteAllText(versionFile, versionText);
                }

                return false;
            }
        }

        // 命中 1.0.0 以前的旧数据：清空整个数据目录并写上当前版本标记，避免重启后死循环。
        ClearDirectoryContents(rootDirectory);
        Directory.CreateDirectory(rootDirectory);
        File.WriteAllText(versionFile, versionText);
        return true;
    }

    private static Version? ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var dashIndex = cleaned.IndexOf('-');
        if (dashIndex >= 0) cleaned = cleaned[..dashIndex];

        return Version.TryParse(cleaned, out var parsed) ? parsed : null;
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }

    private static void ClearDirectoryContents(string rootDirectory)
    {
        foreach (var file in Directory.EnumerateFiles(rootDirectory))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch
            {
                // 个别文件若正被外部程序占用，先跳过，不阻塞其余旧数据清理。
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(rootDirectory))
        {
            try
            {
                NormalizeAttributes(dir);
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // 同上，尽力清理。
            }
        }
    }

    private static void NormalizeAttributes(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            catch
            {
            }
        }
    }
}
