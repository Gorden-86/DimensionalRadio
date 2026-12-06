namespace DimensionalRadio.Core.Wallpaper;

/// <summary>壁纸后端出错时抛这个，消息直接显示在界面上，不要包一层"操作失败"就完事。</summary>
public sealed class WallpaperException(string message) : Exception(message);

/// <summary>
/// 壁纸后端。壁纸渲染和播放控制都在进程内，进度能读到真实位置，所以只暴露闭环校准需要的几件事。
/// </summary>
public interface IWallpaperProvider
{
    string ProviderName { get; }

    bool IsAvailable { get; }

    /// <summary>把桌面切到指定场景资源。资源不存在、进程失败、超时都抛 <see cref="WallpaperException"/>。</summary>
    Task SetSceneAsync(string resourcePath, CancellationToken cancellationToken = default);

    /// <summary>播放 / 暂停当前壁纸。音乐停了壁纸也该停，不然各放各的。</summary>
    Task SetPlayingAsync(bool playing, CancellationToken cancellationToken = default);

    /// <summary>关掉当前壁纸，桌面恢复成系统壁纸。歌曲结束、没匹配到场景时收尾用。</summary>
    Task CloseAsync(CancellationToken cancellationToken = default);

    /// <summary>读当前壁纸播放位置（秒）。读不到返回 null，闭环校准会跳过这一轮。</summary>
    double? ReadPositionSeconds();

    /// <summary>读当前壁纸总时长（秒）。读不到返回 null。</summary>
    double? ReadDurationSeconds();

    /// <summary>按秒精确跳转。成功返回 true。</summary>
    bool SeekSeconds(double seconds);
}
