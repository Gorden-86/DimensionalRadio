using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.ViewModels;

/// <summary>圆环图上的一段彩色弧线，附带描边展开动画所需的虚线长度与级联延迟。</summary>
public sealed record StorageRingSegment(
    Geometry Data,
    Brush Stroke,
    DoubleCollection DashArray,
    double DashLength,
    TimeSpan Delay);

/// <summary>空间页里的一个存储分类条目。</summary>
public sealed partial class StorageCategoryVm : ObservableObject
{
    public StorageCategoryVm(string id, string name, string description, string colorHex,
        long bytes, long cleanableBytes, bool hasAction, string actionLabel)
    {
        Id = id;
        Name = name;
        Description = description;
        ColorHex = colorHex;
        ColorBrush = FreezeBrush(colorHex);
        Bytes = bytes;
        CleanableBytes = cleanableBytes;
        HasAction = hasAction;
        ActionLabel = actionLabel;
        SizeText = FormatBytes(bytes);
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public string ColorHex { get; }
    public Brush ColorBrush { get; }
    public long Bytes { get; }
    public long CleanableBytes { get; }
    public bool HasAction { get; }
    public string ActionLabel { get; }
    public string SizeText { get; }
    [ObservableProperty] private string _percentText = "0%";

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }

    private static Brush FreezeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// 本地空间扫描与按需清理：统计次元电台数据目录与下载目录的真实占用，
/// 按类区分可清理项（未绑定视频、缩略图缓存、日志）与受保护数据（已绑定壁纸、曲库、运行组件）。
/// </summary>
public static class StorageAnalyzer
{
    public const string CategoryApp = "app";
    public const string CategoryVideos = "videos";
    public const string CategoryRuntime = "runtime";
    public const string CategoryCache = "cache";
    public const string CategoryLogs = "logs";
    public const string CategoryData = "data";

    private static readonly string[] VideoExtensions = [".mp4", ".flv", ".mkv", ".webm", ".mov"];

    public sealed record Snapshot(
        long TotalBytes,
        long CleanableBytes,
        IReadOnlyList<StorageCategoryVm> Categories,
        IReadOnlyList<StorageRingSegment> Segments);

    public static Snapshot Scan(RadioRuntime runtime)
    {
        var videoDir = runtime.Settings.VideoDirectory;
        var boundPaths = runtime.Library.BoundResourcePaths()
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 0. 主程序本体（安装目录，排除刚好嵌套在数据目录内的极端情况）
        var appDir = AppContext.BaseDirectory;
        var appBytes = !AppPaths.IsInside(AppPaths.Root, appDir) ? DirectorySize(appDir) : 0;

        // 1. 下载视频（区分已绑定场景与未绑定可清理）
        long videoTotal = 0;
        long videoUnused = 0;
        var videoCount = 0;
        var videoUnusedCount = 0;
        if (Directory.Exists(videoDir))
        {
            foreach (var file in SafeEnumerateFiles(videoDir, SearchOption.TopDirectoryOnly))
            {
                var size = SafeFileSize(file);
                videoTotal += size;
                videoCount++;

                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (VideoExtensions.Contains(ext) && !boundPaths.Contains(Path.GetFullPath(file)))
                {
                    videoUnused += size;
                    videoUnusedCount++;
                }
            }
        }

        // 2. 运行组件与插件（mpv / plugins / themes）
        var runtimeBytes =
            DirectorySize(Path.Combine(AppPaths.Root, "mpv")) +
            DirectorySize(AppPaths.PluginDirectory) +
            DirectorySize(AppPaths.ThemeDirectory);

        // 3. 缩略图与预览缓存（thumbs）
        var (cacheBytes, cacheCount) = DirectoryStats(AppPaths.ThumbnailDirectory);

        // 4. 运行日志（logs + plugins-data/*.log）
        var (logBytes, logCount) = DirectoryStats(AppPaths.LogDirectory);
        var pluginsDataDir = Path.Combine(AppPaths.Root, "plugins-data");
        if (Directory.Exists(pluginsDataDir))
        {
            foreach (var file in SafeEnumerateFiles(pluginsDataDir, SearchOption.TopDirectoryOnly))
            {
                if (!file.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                logBytes += SafeFileSize(file);
                logCount++;
            }
        }

        // 5. 数据库与配置（radio.db / settings.json / plugin-index.json / plugins-data 非日志内容）
        long dataBytes =
            SafeFileSize(AppPaths.DatabasePath) +
            SafeFileSize(AppPaths.DatabasePath + "-wal") +
            SafeFileSize(AppPaths.DatabasePath + "-shm") +
            SafeFileSize(AppPaths.SettingsPath) +
            SafeFileSize(Path.Combine(AppPaths.Root, "plugin-index.json"));
        if (Directory.Exists(pluginsDataDir))
        {
            foreach (var file in SafeEnumerateFiles(pluginsDataDir, SearchOption.AllDirectories))
            {
                if (file.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                dataBytes += SafeFileSize(file);
            }
        }

        var videoDesc = videoCount == 0
            ? "暂无下载视频"
            : videoUnusedCount > 0
                ? $"{videoCount} 个文件，其中 {videoUnusedCount} 个未绑定场景（{StorageCategoryVm.FormatBytes(videoUnused)}）"
                : $"{videoCount} 个文件，均已绑定场景";

        var cacheDesc = cacheCount == 0
            ? "暂无预览缓存"
            : $"{cacheCount} 张场景预览图，清理后按需重新生成";

        var logDesc = logCount == 0
            ? "暂无运行日志"
            : $"{logCount} 个主程序与插件日志文件";

        var categories = new List<StorageCategoryVm>
        {
            new(CategoryApp, "主程序", "次元电台程序本体与运行库", "#818CF8", appBytes, 0, false, string.Empty),
            new(CategoryVideos, "下载视频", videoDesc, "#38BDF8", videoTotal, videoUnused, videoCount > 0, "管理视频"),
            new(CategoryRuntime, "组件与插件", "libmpv、插件与配色包", "#A78BFA", runtimeBytes, 0, true, "插件中心"),
            new(CategoryCache, "预览缓存", cacheDesc, "#34D399", cacheBytes, cacheBytes, cacheBytes > 0, "清理缓存"),
            new(CategoryLogs, "运行日志", logDesc, "#FBBF24", logBytes, logBytes, logBytes > 0, "清理日志"),
            new(CategoryData, "曲库与配置", "曲库数据库、设置与插件状态", "#F472B6", dataBytes, 0, false, string.Empty)
        };

        var total = categories.Sum(c => c.Bytes);
        var cleanable = categories.Sum(c => c.CleanableBytes);

        foreach (var category in categories)
        {
            if (total <= 0 || category.Bytes <= 0)
            {
                category.PercentText = "0%";
            }
            else
            {
                var pct = category.Bytes * 100.0 / total;
                category.PercentText = pct < 0.1 ? "<0.1%" : $"{pct:0.#}%";
            }
        }

        var segments = BuildRingSegments(categories, total);
        return new Snapshot(total, cleanable, categories, segments);
    }

    /// <summary>按分类执行安全清理，返回本次释放的大致字节数。</summary>
    public static long CleanCategory(RadioRuntime runtime, string categoryId) => categoryId switch
    {
        CategoryVideos => CleanUnusedVideos(runtime),
        CategoryCache => CleanDirectoryFiles(AppPaths.ThumbnailDirectory),
        CategoryLogs => CleanLogs(),
        _ => 0
    };

    public static long CleanAll(RadioRuntime runtime) =>
        CleanUnusedVideos(runtime) +
        CleanDirectoryFiles(AppPaths.ThumbnailDirectory) +
        CleanLogs();

    private static long CleanUnusedVideos(RadioRuntime runtime)
    {
        var dir = runtime.Settings.VideoDirectory;
        var before = DirectorySize(dir);
        DownloadSweeper.Clean(dir, runtime.Library.BoundResourcePaths(),
            runtime.Library.ReadResourceUsage(), TimeSpan.Zero);
        var after = DirectorySize(dir);
        return Math.Max(0, before - after);
    }

    private static long CleanLogs()
    {
        long freed = CleanDirectoryFiles(AppPaths.LogDirectory);
        var pluginsDataDir = Path.Combine(AppPaths.Root, "plugins-data");
        if (Directory.Exists(pluginsDataDir))
        {
            foreach (var file in SafeEnumerateFiles(pluginsDataDir, SearchOption.TopDirectoryOnly))
            {
                if (!file.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                freed += TryDeleteFile(file);
            }
        }

        return freed;
    }

    private static long CleanDirectoryFiles(string directory)
    {
        if (!Directory.Exists(directory)) return 0;

        long freed = 0;
        foreach (var file in SafeEnumerateFiles(directory, SearchOption.AllDirectories))
            freed += TryDeleteFile(file);
        return freed;
    }

    private static long TryDeleteFile(string path)
    {
        try
        {
            var size = SafeFileSize(path);
            File.Delete(path);
            return size;
        }
        catch
        {
            // 正在写入的当天日志或被占用的文件跳过即可。
            return 0;
        }
    }

    /// <summary>生成 210×210 圆环的分段弧线几何（半径 86，中心 (105, 105)）。</summary>
    private static IReadOnlyList<StorageRingSegment> BuildRingSegments(IReadOnlyList<StorageCategoryVm> categories, long total)
    {
        if (total <= 0) return [];

        const double cx = 105;
        const double cy = 105;
        const double radius = 86;
        const double minSweep = 3.0;

        var nonEmpty = categories.Where(c => c.Bytes > 0).ToList();
        if (nonEmpty.Count == 0) return [];

        var gap = nonEmpty.Count > 1 ? 2.6 : 0;
        var rawAngles = nonEmpty.Select(c => Math.Max(minSweep, c.Bytes * 360.0 / total)).ToArray();
        var sumAngles = rawAngles.Sum();
        var scale = 360.0 / sumAngles;

        var result = new List<StorageRingSegment>(nonEmpty.Count);
        var startAngle = -90.0; // 从 12 点钟方向顺时针起画

        for (var i = 0; i < nonEmpty.Count; i++)
        {
            var fullSweep = rawAngles[i] * scale;
            var drawSweep = Math.Max(0.8, fullSweep - gap);
            if (nonEmpty.Count == 1) drawSweep = 359.95;

            var startRad = startAngle * Math.PI / 180.0;
            var endRad = (startAngle + drawSweep) * Math.PI / 180.0;

            var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
            var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
                ctx.ArcTo(endPt, new Size(radius, radius), 0, drawSweep > 180, SweepDirection.Clockwise, true, false);
            }
            geometry.Freeze();

            // StrokeDashArray 以 StrokeThickness（22）为单位；把弧长折算成 dash 长度用于顺时针描边展开动画。
            const double strokeThickness = 22.0;
            var arcPx = radius * (drawSweep * Math.PI / 180.0);
            var dashLen = Math.Max(1.0, arcPx / strokeThickness + 1.5);
            var dashArray = new DoubleCollection { dashLen, dashLen };
            dashArray.Freeze();

            result.Add(new StorageRingSegment(geometry, nonEmpty[i].ColorBrush, dashArray, dashLen,
                TimeSpan.FromMilliseconds(i * 55)));
            startAngle += fullSweep;
        }

        return result;
    }

    private static (long Bytes, int Count) DirectoryStats(string path)
    {
        if (!Directory.Exists(path)) return (0, 0);

        long total = 0;
        var count = 0;
        foreach (var file in SafeEnumerateFiles(path, SearchOption.AllDirectories))
        {
            total += SafeFileSize(file);
            count++;
        }

        return (total, count);
    }

    private static long DirectorySize(string path) => DirectoryStats(path).Bytes;

    private static IEnumerable<string> SafeEnumerateFiles(string directory, SearchOption option)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*", option).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }
}
