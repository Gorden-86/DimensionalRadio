using DimensionalRadio.Plugins;

namespace DimensionalRadio.Plugins.LyricsPanel;

/// <summary>
/// 歌词面板插件。在桌面上铺一块苹果风的多行歌词：当前行放大居中、逐字点亮，
/// 上下几句淡着托底，间奏时换成一排呼吸的小点。
/// 数据和主程序自带的桌面歌词卡同源，偏移插件调过的轴这里一并吃。
/// </summary>
public sealed class LyricsPanelPlugin : ILyricsPanelPlugin, ILockablePanelPlugin, IOpenSourcePlugin
{
    private IPluginContext? _context;
    private LyricsPanelWindow? _window;

    public IReadOnlyList<OssNotice> OpenSourceNotices { get; } =
    [
        new("am-lyrics", "1.9.2", "MPL-2.0",
            "https://github.com/binimum/am-lyrics",
            "歌词面板的逐字推进、弹簧参数、间奏呼吸点时序与行间布局参考（WPF 重写）"),
        new("AF Media Bar", "main", "MIT",
            "https://github.com/af-desktop/AF-Media-Bar",
            "歌词前景自适应反色的屏幕采样亮度阈值与迟滞参考")
    ];

    public string Id => "lyrics-panel";

    public string Name => "歌词面板";

    public string Description => "桌面上的多行歌词墙，当前行逐字点亮，前后句淡淡托着";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    /// <summary>窗口注册表：当前摆上桌面的歌词窗。收起时就是空数组。</summary>
    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用歌词面板", "", PluginSettingType.Flag, "false"),
        new("translation", "显示译文", "", PluginSettingType.Flag, "true"),
        new("romanization", "显示罗马音", "", PluginSettingType.Flag, "true"),
        new("background", "显示和声", "", PluginSettingType.Flag, "true"),
        new("autoInverse", "自动反色", "按背景亮度切换深浅字色", PluginSettingType.Flag, "true"),
        new("clickThrough", "点击穿透", "锁定后点击穿透至桌面", PluginSettingType.Flag, "false"),
        new("pinToDesktop", "固定于桌面", "贴在桌面底层，不遮挡其他窗口", PluginSettingType.Flag, "false"),
        new("topmost", "窗口置顶", "", PluginSettingType.Flag, "true", null, null, null, "pinToDesktop=false"),
        new("locked", "锁定位置", "", PluginSettingType.Flag, "false")
    ];

    public void Initialize(IPluginContext context) => _context = context;

    /// <summary>宿主在启动、重载、设置保存后调：按当前设置决定摆上桌面、收走还是刷新参数。</summary>
    public void RefreshPanel()
    {
        var enabled = ReadBool("enabled");

        if (enabled && _window is null)
        {
            _window = new LyricsPanelWindow(Read, WriteSetting) { Title = Name };
            _window.Show();
            ApplySettings();
        }
        else if (!enabled && _window is not null)
        {
            _window.Close();
            _window = null;
        }
        else if (enabled)
        {
            ApplySettings();
        }
    }

    private void ApplySettings() => _window?.ApplyConfig(ReadBool("locked"), ReadBool("topmost"),
        ReadBool("translation", fallback: true), ReadBool("romanization", fallback: true),
        ReadBool("background", fallback: true), ReadBool("autoInverse", fallback: true),
        ReadBool("clickThrough"), ReadBool("pinToDesktop"));

    /// <summary>每帧的歌词状态，直接转给窗口。窗口收起时什么都不做。</summary>
    public void OnLyricsFrame(LyricsPanelFrame frame) => _window?.Render(frame);

    /// <summary>宿主卸载、重载前收尾。可能被调多次，这里天然幂等。</summary>
    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    private void WriteSetting(string key, string value)
    {
        try
        {
            _context?.SetSetting(key, value);
        }
        catch (Exception exception)
        {
            _context?.Log($"写回设置 {key} 失败：{exception.Message}");
        }
    }

    private string Read(string key) => _context?.GetSetting(key) ?? string.Empty;

    private bool ReadBool(string key, bool fallback = false)
    {
        var value = Read(key);
        if (value.Length == 0) return fallback;

        return value is "1" or "true" or "True";
    }
}
