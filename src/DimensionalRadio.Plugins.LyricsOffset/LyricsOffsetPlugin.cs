using System.Globalization;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Plugins.LyricsOffset;

/// <summary>
/// 歌词偏移插件。给歌词时间轴一个整体偏移（正数延后、负数提前），解决"词快了/慢了几秒"。
/// 宿主在歌词入库时按 <see cref="OffsetSeconds"/> 平移，桌面歌词和其它消费方吃到的都是偏移后的轴。
/// 桌面上摆一条控制小胶囊：加减 0.5 秒、一键归零，随手就能对齐。
/// </summary>
public sealed class LyricsOffsetPlugin : IDesktopPanelPlugin, ILockablePanelPlugin, ILyricsTimingPlugin
{
    private IPluginContext? _context;
    private OffsetPanelWindow? _window;

    /// <summary>偏移的缓存值：设置变更宿主会喊 RefreshPanel，到这里刷新，渲染帧只读字段。</summary>
    private double _offset;

    public string Id => "lyrics-offset";

    public string Name => "歌词偏移";

    public string Description => "歌词整体快了或慢了几秒时，用这条小胶囊加减偏移，立刻对齐";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>窗口注册表：当前摆上桌面的偏移条。收起时就是空数组。</summary>
    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public double OffsetSeconds => _offset;

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用偏移条", "", PluginSettingType.Flag, "false"),
        new("pinToDesktop", "固定于桌面", "贴在桌面底层，不遮挡其他窗口", PluginSettingType.Flag, "false"),
        new("locked", "锁定位置", "", PluginSettingType.Flag, "false"),
        new("offset", "偏移（秒）", "正数延后，负数提前", PluginSettingType.Text, "0")
    ];

    public void Initialize(IPluginContext context)
    {
        _context = context;
        ReloadOffset();
    }

    /// <summary>宿主在启动、重载、设置保存后调：按当前设置决定摆上桌面、收走还是刷新数值。</summary>
    public void RefreshPanel()
    {
        var enabled = ReadBool("enabled");

        if (enabled && _window is null)
        {
            ReloadOffset();
            _window = new OffsetPanelWindow(Read, WriteSetting) { Title = Name };
            _window.Show();
        }
        else if (!enabled && _window is not null)
        {
            _window.Close();
            _window = null;
        }
        else if (enabled)
        {
            ReloadOffset();
            _window?.ApplyState(_offset, ReadBool("locked"), ReadBool("pinToDesktop"));
        }
    }

    /// <summary>宿主卸载、重载前收尾。可能被调多次，这里天然幂等。</summary>
    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    private void ReloadOffset()
    {
        var text = Read("offset");
        _offset = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, -10, 10)
            : 0;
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

    private bool ReadBool(string key)
    {
        var value = Read(key);
        return value is "1" or "true" or "True";
    }
}
