using DimensionalRadio.Plugins;

namespace DimensionalRadio.Plugins.SystemMonitor;

/// <summary>
/// 现代 CPU / GPU 性能监视桌面挂件：平滑面积折线图、双环仪表与灵动细条三种形态，
/// 免管理员权限读取 CPU 占用/主频、GPU 占用/温度/显存/功耗、内存与实时网速。
/// </summary>
public sealed class SystemMonitorPlugin : IDesktopPanelPlugin, ILockablePanelPlugin
{
    private IPluginContext? _context;
    private SystemMonitorWindow? _window;

    public string Id => "system-monitor";

    public string Name => "性能监视器";

    public string Description => "现代桌面 CPU/GPU 性能监视挂件，实时平滑面积折线图、双环仪表与灵动细条，支持温度显存功耗与网速";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用性能监视器", "", PluginSettingType.Flag, "false"),
        new("layout", "卡片形态", "双击卡片可快速切换", PluginSettingType.Choice, "仪表盘",
            ["仪表盘", "双环极简", "灵动细条", "次元终端"], "外观"),
        new("theme", "卡片配色", "", PluginSettingType.Choice, "深色玻璃",
            ["跟随程序主题", "深色玻璃", "极夜霓虹", "跟随封面", "浅色玻璃", "透明"], "外观"),
        new("heatColor", "高负载动态变色", "占用超过 65% / 85% 时曲线与圆环渐变为琥珀/珊瑚红",
            PluginSettingType.Flag, "true", null, "外观"),
        new("showNetwork", "显示实时网速", "", PluginSettingType.Flag, "true", null, "外观"),
        new("intervalMs", "采样周期（毫秒）", "", PluginSettingType.Choice, "1000",
            ["500", "1000", "2000"], "采样"),
        new("clickThrough", "透明点击穿透", "透明配色且锁定后点击落到桌面",
            PluginSettingType.Flag, "false", null, null, null, "theme=透明"),
        new("pinToDesktop", "固定于桌面", "贴在桌面底层，不遮挡其他窗口", PluginSettingType.Flag, "false"),
        new("topmost", "窗口置顶", "", PluginSettingType.Flag, "true", null, null, null, "pinToDesktop=false"),
        new("locked", "锁定位置", "", PluginSettingType.Flag, "false")
    ];

    public void Initialize(IPluginContext context) => _context = context;

    public void RefreshPanel()
    {
        var enabled = ReadBool("enabled");
        if (enabled && _window is null && _context is not null)
        {
            _window = new SystemMonitorWindow(_context, ReadConfig, WriteSetting)
            {
                Title = Name
            };
            _window.Show();
        }
        else if (!enabled && _window is not null)
        {
            _window.Close();
            _window = null;
        }
        else if (enabled && _window is not null)
        {
            _window.ApplyConfig(ReadConfig());
        }
    }

    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    private MonitorWidgetConfig ReadConfig()
    {
        var interval = int.TryParse(Read("intervalMs"), out var ms)
            ? Math.Clamp(ms, 400, 5000)
            : 1000;

        return new MonitorWidgetConfig(
            Layout: Read("layout") is { Length: > 0 } l ? l : "仪表盘",
            Theme: Read("theme") is { Length: > 0 } t ? t : "深色玻璃",
            HeatColor: ReadBool("heatColor", fallback: true),
            ShowNetwork: ReadBool("showNetwork", fallback: true),
            IntervalMs: interval,
            PinToDesktop: ReadBool("pinToDesktop"),
            Topmost: ReadBool("topmost", fallback: true),
            Locked: ReadBool("locked"),
            ClickThrough: ReadBool("clickThrough"));
    }

    private string Read(string key) => _context?.GetSetting(key) ?? string.Empty;

    private void WriteSetting(string key, string value)
    {
        try
        {
            _context?.SetSetting(key, value);
        }
        catch (Exception ex)
        {
            _context?.Log($"写回设置 {key} 失败：{ex.Message}");
        }
    }

    private bool ReadBool(string key, bool fallback = false)
    {
        var value = Read(key);
        if (value.Length == 0) return fallback;
        return value is "1" or "true" or "True";
    }
}
