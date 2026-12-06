namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// libmpv DLL 在哪。它是运行时插件，插件中心装到数据根下的 mpv 目录；
/// 开发时没装运行时，就退回程序目录自带的那份。
/// </summary>
public static class MpvLibrary
{
    /// <summary>运行时插件的安装目录。</summary>
    public static string RuntimeDirectory => Path.Combine(AppPaths.Root, "mpv");

    public static string ResolvePath()
    {
        var installed = Path.Combine(RuntimeDirectory, "libmpv-2.dll");
        if (File.Exists(installed)) return installed;

        return Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll");
    }

    /// <summary>有没有可用的 DLL。界面拿它决定视频相关入口要不要灰掉。</summary>
    public static bool IsAvailable() => File.Exists(ResolvePath());
}
