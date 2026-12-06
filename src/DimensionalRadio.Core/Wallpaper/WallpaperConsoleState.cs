namespace DimensionalRadio.Core.Wallpaper;

/// <summary>壁纸控制台读到的实时状态。</summary>
public sealed record WallpaperConsoleState(
    double PositionSeconds,
    double DurationSeconds,
    double OffsetSeconds,
    bool HasManualOffset);
