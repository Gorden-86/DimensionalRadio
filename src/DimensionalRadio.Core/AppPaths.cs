namespace DimensionalRadio.Core;

/// <summary>
/// 程序运行时数据的位置。不写进安装目录，避免 Program Files 只读的问题。
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// 数据根目录。默认在本地应用数据下；跑测试时用环境变量指到临时目录，免得污染真实日志。
    /// </summary>
    public static string Root { get; } = ResolveRoot();

    public const string DataVersionFileName = "data-version.txt";

    public static string DataVersionPath => Path.Combine(Root, DataVersionFileName);
    public static string DatabasePath => Path.Combine(Root, "radio.db");
    public static string SettingsPath => Path.Combine(Root, "settings.json");
    public static string LogDirectory => Path.Combine(Root, "logs");
    public static string PluginDirectory => Path.Combine(Root, "plugins");

    /// <summary>卸载时删不掉的文件记在这里，下次启动（插件还没加载）时补删。</summary>
    public static string PendingDeletePath => Path.Combine(Root, "pending-delete.txt");
    public static string ThemeDirectory => Path.Combine(Root, "themes");

    /// <summary>视频场景的预览帧，一个场景一张，抓到就存着复用。</summary>
    public static string ThumbnailDirectory => Path.Combine(Root, "thumbs");

    /// <summary>
    /// 把外来的标识符变成安全的文件/目录名。
    /// 清单里的 id、压缩包里的条目都可能是任意字符串，只留字母数字和 - _ .，
    /// 别的一律丢掉。首尾的点也去掉 —— 单个 ".." 拼出来就是父目录。
    /// </summary>
    public static string SanitizeName(string value, string fallback)
    {
        var safe = new string(value.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray()).Trim('.');
        return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
    }

    /// <summary>
    /// target 是不是真在 root 里面。
    /// 只比字符串前缀会漏：plugins\bilibili-evil 也以 plugins 开头，但它不在 plugins 里。
    /// </summary>
    public static bool IsInside(string root, string target)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(target));

        return !Path.IsPathRooted(relative)
            && !relative.StartsWith("..", StringComparison.Ordinal)
            && relative != ".";
    }

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(ThumbnailDirectory);
    }

    private static string ResolveRoot()
    {
        var custom = Environment.GetEnvironmentVariable("DIMENSIONAL_RADIO_HOME");
        return string.IsNullOrWhiteSpace(custom)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DimensionalRadio")
            : custom;
    }
}
