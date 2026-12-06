using DimensionalRadio.Plugins;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.MediaCard;

/// <summary>
/// 桌面迷你媒体卡片插件：静息态展示封面、曲目跑马灯与逐字歌词，
/// 鼠标悬停时平滑让位给播控条和可拖动波浪进度条。
/// </summary>
public sealed class MediaCardPlugin : ILyricsPanelPlugin, ILockablePanelPlugin
{
    private IPluginContext? _context;
    private MediaCardWindow? _window;

    public string Id => "media-card";

    public string Name => "媒体卡片";

    public string Description => "桌面迷你媒体卡片：封面、逐字歌词、悬停播控与可拖动波浪进度条";

    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Author => "Gorden";

    public string Copyright => "© Gorden";

    public IReadOnlyList<IManagedPanelWindow> ManagedWindows => _window is null ? [] : [_window];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("enabled", "启用媒体卡片", "", PluginSettingType.Flag, "false"),
        new("theme", "卡片配色", "", PluginSettingType.Choice, "深色",
            ["跟随程序主题", "深色", "浅色", "透明", "封面取色"], "外观", null, null),
        new("coverBackdrop", "封面模糊底图", "深色或封面取色下叠加柔和的模糊封面底图",
            PluginSettingType.Flag, "true", null, "外观", null, null),
        new("accentFromCover", "强调色跟随封面", "进度条与播放键取封面主色",
            PluginSettingType.Flag, "true", null, "外观", null, null),
        new("autoInverse", "透明底自动反色", "透明配色下按桌面亮度切换深浅字色",
            PluginSettingType.Flag, "true", null, "外观", null, "theme=透明"),
        new("wavyProgress", "波浪进度条", "悬停展开时用律动波浪线，关闭为直线",
            PluginSettingType.Flag, "true", null, "外观", null, null),
        new("spectrumMode", "卡片频谱", "静息态在右下角或底边显示实时音频频谱",
            PluginSettingType.Choice, "右下角迷你", ["关闭", "右下角迷你", "底边沉浸式"], "频谱", null, null),
        new("spectrumStyle", "频谱样式", "",
            PluginSettingType.Choice, "柱状", ["柱状", "对称柱状", "像素柱", "波形", "光点", "面积"], "频谱", null, null),
        new("spectrumBands", "柱数", "",
            PluginSettingType.Choice, "16", ["12", "16", "20", "24", "32"], "频谱", null, null),
        new("spectrumSensitivity", "灵敏度", "百分比",
            PluginSettingType.Choice, "100", ["50", "80", "100", "150", "200", "300"], "频谱", null, null),
        new("romanization", "显示罗马音", "", PluginSettingType.Flag, "true"),
        new("translation", "显示译文", "", PluginSettingType.Flag, "true"),
        new("clickThrough", "透明点击穿透", "透明配色且锁定后点击直接落到桌面",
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
            _window = new MediaCardWindow(_context, Read, WriteSetting) { Title = Name };
            _window.Show();
            ApplySettings();
        }
        else if (!enabled && _window is not null)
        {
            _window.Close();
            _window = null;
        }
        else if (enabled && _window is not null)
        {
            ApplySettings();
            _window.SyncPlayback();
        }
    }

    public void OnLyricsFrame(LyricsPanelFrame frame) => _window?.Render(frame);

    public void Shutdown()
    {
        _window?.Close();
        _window = null;
        _context = null;
    }

    private void ApplySettings()
    {
        var bands = int.TryParse(Read("spectrumBands"), out var parsedBands)
            ? Math.Clamp(parsedBands, 12, 32)
            : 16;
        var sensitivity = int.TryParse(Read("spectrumSensitivity"), out var parsedSens)
            ? Math.Clamp(parsedSens, 10, 400)
            : 100;

        _window?.ApplyConfig(new MediaCardConfig(
            Theme: Read("theme") is { Length: > 0 } t ? t : "深色",
            CoverBackdrop: ReadBool("coverBackdrop", fallback: true),
            AccentFromCover: ReadBool("accentFromCover", fallback: true),
            AutoInverse: ReadBool("autoInverse", fallback: true),
            WavyProgress: ReadBool("wavyProgress", fallback: true),
            SpectrumMode: Read("spectrumMode") is { Length: > 0 } sm ? sm : "右下角迷你",
            SpectrumStyle: ParseStyle(Read("spectrumStyle")),
            SpectrumBands: bands,
            SpectrumSensitivity: sensitivity,
            ShowRomanization: ReadBool("romanization", fallback: true),
            ShowTranslation: ReadBool("translation", fallback: true),
            ClickThrough: ReadBool("clickThrough"),
            PinToDesktop: ReadBool("pinToDesktop"),
            Topmost: ReadBool("topmost", fallback: true),
            Locked: ReadBool("locked")));
    }

    private static SpectrumStyle ParseStyle(string value) => value switch
    {
        "对称柱状" => SpectrumStyle.MirroredBars,
        "像素柱" => SpectrumStyle.PixelBars,
        "波形" => SpectrumStyle.Waveform,
        "光点" => SpectrumStyle.Dots,
        "面积" => SpectrumStyle.Area,
        _ => SpectrumStyle.Bars
    };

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
