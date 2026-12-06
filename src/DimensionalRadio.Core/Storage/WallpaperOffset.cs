namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 用户手动摆过的壁纸进度偏差。下次切到同一段视频就按这个偏差对位，
/// 以后做作品源导出时也是现成数据。
/// </summary>
public sealed record WallpaperOffset(
    string VideoKey,
    string SourceId,
    string VideoPath,
    double OffsetSeconds,
    DateTimeOffset UpdatedAt);
