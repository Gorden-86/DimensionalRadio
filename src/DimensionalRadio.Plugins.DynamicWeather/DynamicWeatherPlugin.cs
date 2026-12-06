using System.Reflection;
using DimensionalRadio.Plugins;

[assembly: AssemblyMetadata("PluginFooter",
    "数据来源：天气、空气质量与地理编码由 Open-Meteo.com 提供（CC BY 4.0）\n自动 IP 定位服务：useragentinfo / IPIP.NET / ipwho.is")]

namespace DimensionalRadio.Plugins.DynamicWeather;

/// <summary>
/// 动态天气桌面挂件插件：实时雨雪晴云雷电粒子与窗口拖拽惯性，支持国内 IP 自动定位与中文城市查询。
/// </summary>
public sealed class DynamicWeatherPlugin : IDesktopPanelPlugin, ILockablePanelPlugin, IOpenSourcePlugin, ILegalNoticePlugin
{
    private IPluginContext? _context;
    private DynamicWeatherWindow? _window;

    public string Id => "dynamic-weather";

    public string Name => "动态天气";

    public string Description => "桌面动态天气挂件，实时粒子动效、拖拽惯性与音乐联动，支持国内自动定位、中文城市与未来预报";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    public string PrivacyPolicy =>
        """
        - **定位请求**：城市设为「自动」或留空时，会向第三方 IP 定位接口（useragentinfo / IPIP.NET / ipwho.is）查询当前公网 IP 对应的城市级位置；若手动填写城市名，则不会发起 IP 定位请求。
        - **天气请求**：仅将城市经纬度发送到 Open-Meteo 公开接口获取实时天气、未来预报与空气质量数据，不上传任何个人身份信息。
        - **本地缓存**：定位结果与天气数据仅缓存在本机，受对应第三方服务商的隐私政策约束。
        """;

    public string TermsOfUse =>
        """
        - 气象、空气质量与地理编码数据由 Open-Meteo.com 提供（CC BY 4.0），预报信息仅供参考。
        """;

    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("Open-Meteo", "API", "CC BY 4.0",
            "https://open-meteo.com/", "实时天气、未来预报、空气质量与地理编码开放数据")
    ];

    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用动态天气", "", PluginSettingType.Flag, "false"),
        new("city", "城市", "留空或填「自动」按 IP 定位，也可直接填中文城市名（如 上海、成都）",
            PluginSettingType.Text, "自动"),
        new("layout", "卡片形态", "双击卡片可快速切换", PluginSettingType.Choice, "完整",
            ["精简", "完整"], "外观"),
        new("theme", "卡片配色", "", PluginSettingType.Choice, "随天气昼夜",
            ["随天气昼夜", "跟随程序主题", "深色玻璃", "浅色玻璃", "透明"], "外观"),
        new("autoInverse", "透明底自动反色", "透明配色下按桌面亮度切换深浅字色",
            PluginSettingType.Flag, "true", null, "外观", null, "theme=透明"),
        new("hideEffectsWhenTransparent", "透明下隐藏天气特效", "透明配色下不显示雨雪晴云粒子，只保留纯净文字与图标",
            PluginSettingType.Flag, "false", null, "外观", null, "theme=透明"),
        new("enableAnimation", "动态粒子效果", "晴天光晕、飘云、雨雪与雷电动画",
            PluginSettingType.Flag, "true", null, "外观"),
        new("audioReactive", "音乐节拍联动", "播放音乐时天气光晕、雨雪与星辰随低频鼓点轻微律动",
            PluginSettingType.Flag, "true", null, "外观"),
        new("refreshMinutes", "刷新间隔（分钟）", "", PluginSettingType.Choice, "30",
            ["15", "30", "60"], "数据"),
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
            _window = new DynamicWeatherWindow(_context, ReadConfig, WriteSetting)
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

    private WeatherWidgetConfig ReadConfig()
    {
        var city = Read("city").Trim();
        if (city.Length == 0) city = "自动";

        var refreshMinutes = int.TryParse(Read("refreshMinutes"), out var m)
            ? Math.Clamp(m, 10, 180)
            : 30;

        return new WeatherWidgetConfig(
            CityQuery: city,
            Compact: Read("layout") == "精简",
            Theme: Read("theme") is { Length: > 0 } t ? t : "随天气昼夜",
            AutoInverse: ReadBool("autoInverse", fallback: true),
            HideEffectsWhenTransparent: ReadBool("hideEffectsWhenTransparent"),
            EnableAnimation: ReadBool("enableAnimation", fallback: true),
            AudioReactive: ReadBool("audioReactive", fallback: true),
            RefreshMinutes: refreshMinutes,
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
