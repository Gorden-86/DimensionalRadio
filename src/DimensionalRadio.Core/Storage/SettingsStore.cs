using System.Text.Json;
using System.Text.Json.Serialization;
using DimensionalRadio.Core.Plugins;

namespace DimensionalRadio.Core.Storage;

/// <summary>切歌通知的屏幕停靠位置（6 个锚点）。</summary>
public enum TrackToastPosition
{
    TopCenter,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomCenter,
    BottomRight
}

/// <summary>鼠标悬停在切歌通知上时的交互行为。</summary>
public enum TrackToastHoverMode
{
    ShowControls,
    PauseOnly
}

/// <summary>
/// 用户设置。只放真正会影响行为的项，不做"设了也没反应"的开关。
/// </summary>
public sealed class RadioSettings
{
    /// <summary>NVIDIA 驱动层视频超分（VSR），需要 RTX 卡且驱动已开启 RTX 视频增强。</summary>
    public bool EnableVsr { get; set; } = false;

    /// <summary>Intel 驱动层视频超分（VSR），需要 Intel 10 代及以上核显或 Arc 独显。</summary>
    public bool EnableIntelVsr { get; set; } = false;

    /// <summary>NVIDIA 驱动层 SDR→HDR，需要 RTX 卡 + HDR10 显示器 + 系统 HDR 已开。</summary>
    public bool EnableRtxHdr { get; set; } = false;

    /// <summary>AMD FidelityFX Super Resolution 1.0 shader（MIT），全显卡可用的空间超分。</summary>
    public bool EnableFsr { get; set; } = false;

    /// <summary>Anime4K 动漫超分预设（MIT），全显卡可用的动漫线条恢复与 2x 超分。</summary>
    public bool EnableAnime4K { get; set; } = false;

    /// <summary>NIS shader（MIT），非 RTX 卡也能用的放大锐化兜底；默认关闭。</summary>
    public bool EnableNis { get; set; } = false;

    /// <summary>mpv 内置画面去色带（deband），消除低码率二次元视频暗部与渐变色块断层。</summary>
    public bool EnableDeband { get; set; } = false;

    /// <summary>壁纸渲染到哪块显示器，0 是主屏。</summary>
    public int WallpaperMonitor { get; set; } = 0;

    /// <summary>识别到场景后是否自动切壁纸。关掉之后只能手动点切换。</summary>
    public bool AutoSwitchEnabled { get; set; } = true;

    /// <summary>匹配置信度低于这个值就不认，宁可显示普通音乐。</summary>
    public double ConfidenceThreshold { get; set; } = 0.7;

    /// <summary>两次自动切换之间的最小间隔，避免连续切歌时壁纸闪个不停。</summary>
    public int CooldownSeconds { get; set; } = 20;

    /// <summary>启动后是否立刻开始监听系统媒体。</summary>
    public bool MonitorOnStartup { get; set; } = true;

    /// <summary>
    /// 是否允许读网易云 / 酷狗的进程内存来补充进度。只影响这两个客户端，别的播放器拿 SMTC 的值。
    /// 关掉之后行为和不支持内存读取时一样。
    /// </summary>
    public bool UsePlaybackSupplement { get; set; } = true;

    /// <summary>封面画质增强：当网易云等播放器经由 SMTC 给出的缩略图偏糊时，自动从内存元数据 URL 拉取高清封面。</summary>
    public bool EnhanceCoverArtwork { get; set; } = true;

    /// <summary>预览播放器的音量，0-100。下次打开选片窗口沿用。</summary>
    public double PreviewVolume { get; set; } = 70;

    /// <summary>预览播放器上次是不是静音状态。</summary>
    public bool PreviewMuted { get; set; }

    /// <summary>预览播放器上次的倍速。</summary>
    public double PreviewSpeed { get; set; } = 1.0;

    /// <summary>下载的壁纸视频放哪儿。空着就用数据目录下的 videos。</summary>
    public string DownloadDirectory { get; set; } = string.Empty;

    /// <summary>启动时清掉下载目录里好几天没被任何作品绑定的视频。</summary>
    public bool CleanUnusedVideos { get; set; } = true;

    /// <summary>任务栏缩略图显示正在播的封面。关着就是系统默认的窗口快照。</summary>
    public bool TaskbarCover { get; set; } = true;

    /// <summary>检测到前台有全屏应用或游戏时自动暂停动态壁纸。</summary>
    public bool PauseOnFullscreen { get; set; } = true;

    /// <summary>切歌时在屏幕顶部弹出灵动岛气泡通知。</summary>
    public bool TrackToastEnabled { get; set; } = true;

    /// <summary>切歌通知停留时长（秒），外围描边画完一圈的时间即为此值。</summary>
    public double TrackToastDurationSeconds { get; set; } = 4.0;

    /// <summary>切歌通知显示位置，默认屏幕顶部居中。</summary>
    public TrackToastPosition TrackToastPosition { get; set; } = TrackToastPosition.TopCenter;

    /// <summary>鼠标悬停在切歌通知上时：切换为播控按钮，或仅暂停倒计时画圈。</summary>
    public TrackToastHoverMode TrackToastHoverMode { get; set; } = TrackToastHoverMode.ShowControls;

    /// <summary>切歌通知显示的显示器编号列表（0 为主屏，空列表默认仅主屏；支持多选同时显示）。</summary>
    public List<int> TrackToastMonitors { get; set; } = [];

    /// <summary>检测到全屏游戏或视频时是否仍弹出切歌通知。</summary>
    public bool TrackToastShowInFullscreen { get; set; } = false;

    /// <summary>忽略 Chrome、Edge、Firefox 等浏览器的 SMTC 媒体信息，避免网页视频抢占正在播放的音乐。</summary>
    public bool IgnoreBrowserSmtc { get; set; } = true;

    /// <summary>全局快捷键总开关。关闭时不注册任何系统热键。</summary>
    public bool HotkeysEnabled { get; set; } = true;

    /// <summary>全局快捷键映射（动作 id → 按键文本，空串表示禁用）。</summary>
    public Dictionary<string, string> Hotkeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>下载视频实际落在哪个目录。设置里没填就是数据目录下的 videos。</summary>
    [JsonIgnore]
    public string VideoDirectory => string.IsNullOrWhiteSpace(DownloadDirectory)
        ? Path.Combine(AppPaths.Root, "videos")
        : DownloadDirectory.Trim();

    /// <summary>
    /// 拷一份再改。设置页保存的是整份设置，直接改当前这份会把别的字段
    /// （比如预览播放器的音量）当成默认值一起写回去。
    /// </summary>
    public RadioSettings Clone()
    {
        var copy = (RadioSettings)MemberwiseClone();
        copy.PluginValues = new Dictionary<string, string>(PluginValues, StringComparer.OrdinalIgnoreCase);
        copy.Hotkeys = new Dictionary<string, string>(Hotkeys, StringComparer.OrdinalIgnoreCase);
        copy.TrackToastMonitors = [.. TrackToastMonitors];
        return copy;
    }

    /// <summary>读插件设置；没存过就返回插件自己声明的默认值。</summary>
    public string GetPluginValue(string pluginId, string key, string fallback) =>
        PluginValues.TryGetValue($"{pluginId}.{key}", out var value) ? value : fallback;

    public void SetPluginValue(string pluginId, string key, string value) =>
        PluginValues[$"{pluginId}.{key}"] = value;

    /// <summary>插件清单走哪条线路。默认官方地址，连不上可以在设置里换 CDN。</summary>
    public PluginMirror PluginMirror { get; set; } = PluginMirror.GitHub;

    /// <summary>配色方案的文件名后缀，对应 Styles/Palette.{值}.xaml。</summary>
    public string ColorScheme { get; set; } = "Dark";

    /// <summary>程序界面强调色是否随当前播放歌曲的封面主色动态变化。</summary>
    public bool FollowCoverAccent { get; set; } = false;

    /// <summary>正在播放页底部实时频谱是否跟随当前歌曲封面主色。</summary>
    public bool NowPlayingSpectrumFollowCover { get; set; } = true;

    /// <summary>是否已完成首次启动引导（同意隐私政策并完成初始偏好）。</summary>
    public bool OnboardingCompleted { get; set; } = false;

    /// <summary>是否发送匿名使用统计（仅上报软件版本、语言、匿名启动计数与脱敏崩溃摘要）。</summary>
    public bool TelemetryEnabled { get; set; } = true;

    /// <summary>本地随机生成的统一匿名标识，用于去重统计独立用户，不绑定硬件或账号。</summary>
    public string AnonymousClientId { get; set; } = string.Empty;

    /// <summary>导出作品包（.drpack）时的默认作者署名，留空表示匿名。</summary>
    public string PackAuthor { get; set; } = string.Empty;

    /// <summary>用户选择「忽略此版本」的主程序版本号，启动自动检测时跳过该版本。</summary>
    public string IgnoredUpdateVersion { get; set; } = string.Empty;

    /// <summary>
    /// 开发者模式：跳过插件来源校验，目录里的 DLL 不对 MD5 也照常加载。
    /// 只给开发者调试自己编译的插件用，普通用户开了等于给任意代码开门，默认关。
    /// </summary>
    public bool AllowUnverifiedPlugins { get; set; }

    /// <summary>
    /// 插件设置项的值，键是「插件id.设置项key」。
    /// 插件只认自己的键，主程序不解释里面的内容。
    /// </summary>
    public Dictionary<string, string> PluginValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>设置文件读写。坏文件当没设置过，不让程序起不来。</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public RadioSettings Current { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsPath)) return;

            var json = File.ReadAllText(AppPaths.SettingsPath);
            Current = JsonSerializer.Deserialize<RadioSettings>(json, Options) ?? new RadioSettings();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("设置文件读取失败，改用默认设置", exception);
            Current = new RadioSettings();
        }
    }

    public void Save(RadioSettings settings)
    {
        Current = settings;

        try
        {
            AppPaths.EnsureCreated();
            var temp = AppPaths.SettingsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, AppPaths.SettingsPath, overwrite: true);
        }
        catch (Exception exception)
        {
            RadioLog.Error("设置保存失败", exception);
            throw;
        }
    }
}
