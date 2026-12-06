namespace DimensionalRadio.Plugins.NixieClock;

/// <summary>
/// 辉光管时钟插件。真辉光管照片贴图，琥珀色的《命运石之门》桌面钟。
/// 插件只管自己的窗口和视觉，生命周期、设置页都交给宿主。
/// </summary>
public sealed class NixieClockPlugin : IDesktopPanelPlugin, ILockablePanelPlugin, IOpenSourcePlugin
{
    private IPluginContext? _context;
    private NixieClockWindow? _window;

    /// <summary>窗口注册表：当前摆上桌面的时钟窗。收起时就是空数组，宿主全体锁定指令只发给在桌上的。</summary>
    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public string Id => "nixie-clock";

    public string Name => "辉光管时钟";

    public string Description => "桌面上的辉光管时钟，真辉光管照片贴图，命运石之门同款复古感";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    /// <summary>管子贴图取自 Asterecho/Nixie 的真管照片，README 声明允许魔改，仓库没有正式 LICENSE。</summary>
    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("Asterecho/Nixie", "1.0.0", "README 声明允许魔改（无 LICENSE 文件）",
            "https://github.com/Asterecho/Nixie", "辉光管真管照片贴图")
    ];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        // 开关在前，外观细节全收进"外观"抽屉；带 Choices 的项 Group 必须紧跟数组。
        new("enabled", "启用辉光管时钟", "", PluginSettingType.Flag, "false"),
        new("pinToDesktop", "固定于桌面", "贴在桌面底层，不遮挡其他窗口", PluginSettingType.Flag, "false"),
        new("always-on-top", "窗口置顶", "", PluginSettingType.Flag, "true", null, null, null, "pinToDesktop=false"),
        new("show-seconds", "显示秒数", "", PluginSettingType.Flag, "true"),
        new("use-24-hour", "24 小时制", "", PluginSettingType.Flag, "true"),
        new("click-through", "点击穿透", "锁定且无底框时穿透空白区", PluginSettingType.Flag, "false"),
        new("clock-size", "时钟尺寸", "", PluginSettingType.Choice, "中",
            ["小", "中", "大"], "外观"),
        new("show-background", "显示底框", "", PluginSettingType.Flag, "true", null, "外观"),
        new("divergence-mode", "世界线探测器", "双击窗口切换", PluginSettingType.Flag, "false"),
        new("divergence-odds", "世界线变动率几率", "彩蛋命中 1.048596 的概率，1/N，选「1」就是必中。",
            PluginSettingType.Choice, "4096", ["4096", "512", "64", "8", "1"],
            Category: PluginSettingCategory.Developer),
        new("divergence-odds-others", "其他特殊世界线到达概率", "彩蛋命中其余已知世界线随机到达一条的概率，1/N，选「1」就是每次必中。",
            PluginSettingType.Choice, "4096", ["4096", "512", "64", "8", "1"],
            Category: PluginSettingCategory.Developer),
    ];

    public void Initialize(IPluginContext context) => _context = context;

    /// <summary>宿主在启动、重载、设置保存后调：按当前设置决定摆上桌面、收走还是重摆。</summary>
    public void RefreshPanel()
    {
        var enabled = ReadBool("enabled");
        if (enabled && _window is null)
        {
            _window = new NixieClockWindow(ReadConfig, WriteSetting)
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
        else if (enabled)
        {
            _window?.ApplyConfig(ReadConfig());
        }
    }

    /// <summary>宿主卸载、重载前收尾：关窗口，计时器和动画随窗口 OnClosed 停。可能被调多次，这里天然幂等。</summary>
    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    /// <summary>把设置解析成窗口认的配置。尺寸档在这里定死语义。</summary>
    private NixieConfig ReadConfig()
    {
        return new NixieConfig(
            ReadBool("always-on-top"),
            ReadBool("pinToDesktop"),
            ReadBool("show-seconds"),
            ReadBool("use-24-hour"),
            SizeOf(Read("clock-size")),
            ReadBool("show-background"),
            ReadBool("divergence-mode"),
            DivergenceOdds(Read("divergence-odds")),
            DivergenceOdds(Read("divergence-odds-others")),
            ReadBool("locked"),
            ReadBool("click-through"));
    }

    /// <summary>彩蛋命中几率 1/N，在设置页的「开发者选项」抽屉里调。默认 1/4096。</summary>
    private static int DivergenceOdds(string setting) =>
        int.TryParse(setting, out var odds) && odds >= 1 ? odds : 4096;

    private static double SizeOf(string setting) => setting switch
    {
        "小" => 96,
        "大" => 176,
        _ => 130
    };

    private string Read(string key) => _context?.GetSetting(key) ?? string.Empty;

    /// <summary>窗口右键菜单的写回入口：宿主进内存、落盘、喊重摆。</summary>
    private void WriteSetting(string key, string value) => _context?.SetSetting(key, value);

    private bool ReadBool(string key) => Read(key) is "1" or "true" or "True";
}
