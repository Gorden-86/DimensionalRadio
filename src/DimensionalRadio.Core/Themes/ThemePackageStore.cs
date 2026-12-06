using System.IO.Compression;
using DimensionalRadio.Core;

namespace DimensionalRadio.Core.Themes;

/// <summary>
/// 已安装的样式包。都放在 <c>%LocalAppData%\DimensionalRadio\themes\{id}\</c> 下，
/// 一个目录一个包，装和删都是整目录操作。
/// </summary>
public sealed class ThemePackageStore
{
    public string Root => AppPaths.ThemeDirectory;

    public IReadOnlyList<ThemePackage> LoadAll()
    {
        if (!Directory.Exists(Root)) return [];

        var result = new List<ThemePackage>();

        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            if (ThemePackageLoader.Load(directory) is { } package) result.Add(package);
        }

        return result;
    }

    /// <summary>
    /// 把下载好的样式包 zip 解开并登记。解压前逐项检查落点，防止包里的路径跳出目录。
    /// </summary>
    public ThemePackage Install(string archivePath, string packageId)
    {
        var target = Path.Combine(Root, AppPaths.SanitizeName(packageId, "theme"));
        var staging = target + ".installing";

        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);

        try
        {
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in archive.Entries)
                {
                    var destination = Path.GetFullPath(Path.Combine(staging, entry.FullName));

                    if (!AppPaths.IsInside(staging, destination))
                        throw new ThemePackageException($"样式包里有越界路径：{entry.FullName}");

                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }

            if (ThemePackageLoader.Load(staging) is null)
                throw new ThemePackageException("样式包里没有可用的 theme.json");

            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
        }
        catch (Exception exception)
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            if (exception is ThemePackageException) throw;
            throw new ThemePackageException($"样式包解压失败：{exception.Message}");
        }

        return ThemePackageLoader.Load(target)
            ?? throw new ThemePackageException("样式包里没有可用的 theme.json");
    }

    public void Remove(string packageId)
    {
        var target = Path.Combine(Root, AppPaths.SanitizeName(packageId, "theme"));
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }

}
