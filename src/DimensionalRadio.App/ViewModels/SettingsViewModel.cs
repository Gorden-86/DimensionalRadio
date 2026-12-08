using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Themes;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Themes;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using Microsoft.Win32;

namespace DimensionalRadio.App.ViewModels;

/// <summary>界面上的一条线路选项；原地更新 Label，避免替换 ItemsSource 导致 ComboBox 丢失选中项。</summary>
public sealed partial class MirrorOption(PluginMirror value, string label) : ObservableObject
{
    public PluginMirror Value { get; } = value;

    [ObservableProperty] private string _label = label;

    public override string ToString() => Label;
}
public sealed record TrackToastHoverModeOption(TrackToastHoverMode Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>通知页多选显示器的单条勾选项。</summary>
public partial class ToastMonitorOption(int index, string label, bool isSelected, Action? onChanged = null) : ObservableObject
{
    public int Index { get; } = index;
    public string Label { get; } = label;

    [ObservableProperty] private bool _isSelected = isSelected;

    partial void OnIsSelectedChanged(bool value) => onChanged?.Invoke();
}

/// <summary>设置页全局搜索命中项。</summary>
public sealed record SettingsSearchEntry(
    string Title,
    string Category,
    string Subtitle,
    string Keywords,
    Action Navigate)
{
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
}

/// <summary>一套配色或样式包卡片。Package 不为空表示这是装进来的样式包。</summary>
public sealed partial class ColorSchemeOption : ObservableObject
{
    public ColorSchemeOption(
        string id,
        string label,
        Brush background,
        Brush panel,
        Brush accent,
        Brush text,
        ThemePackage? package = null,
        ImageSource? backgroundPreview = null)
    {
        Id = id;
        Label = label;
        Background = background;
        Panel = panel;
        Accent = accent;
        Text = text;
        Package = package;
        BackgroundPreview = backgroundPreview;
    }

    public string Id { get; }
    public string Label { get; }
    public Brush Background { get; }
    public Brush Panel { get; }
    public Brush Accent { get; }
    public Brush Text { get; }
    public ThemePackage? Package { get; }
    public ImageSource? BackgroundPreview { get; }

    public bool IsImportTile { get; }
    public bool IsThemePackage => Package is not null;
    public bool IsNormalTile => !IsImportTile;
    public bool HasPreview => BackgroundPreview is not null;
    public bool HasBackground => Package?.BackgroundPath is not null;
    public bool HasCustomIcons => Package is { Icons.Count: > 0 };
    public string Subtitle => Package is null ? string.Empty : $"{Package.Author} · v{Package.Version}";

    [ObservableProperty] private bool _isSelected;

    /// <summary>外观页样式包网格末尾的「+ 导入本地样式包」占位卡。</summary>
    public static ColorSchemeOption CreateImportTile() => new(isImportTile: true);

    private ColorSchemeOption(bool isImportTile)
    {
        IsImportTile = isImportTile;
        Id = string.Empty;
        Label = string.Empty;
        Background = Brushes.Transparent;
        Panel = Brushes.Transparent;
        Accent = Brushes.Transparent;
        Text = Brushes.Transparent;
    }
}

/// <summary>设置页里的一条全局快捷键配置行。</summary>
public sealed partial class HotkeyItemVm : ObservableObject
{
    public HotkeyItemVm(string id, string label, string defaultGesture, string gesture, bool isConflict)
    {
        Id = id;
        Label = label;
        DefaultGesture = defaultGesture;
        _gesture = gesture;
        _isConflict = isConflict;
    }

    public string Id { get; }
    public string Label { get; }
    public string DefaultGesture { get; }

    [ObservableProperty] private string _gesture;
    [ObservableProperty] private bool _isConflict;
    [ObservableProperty] private bool _isRecording;

    public string ButtonText => IsRecording
        ? "请按下快捷键…"
        : string.IsNullOrWhiteSpace(Gesture) ? "未绑定" : Gesture;

    public bool HasGesture => !string.IsNullOrWhiteSpace(Gesture);

    partial void OnGestureChanged(string value)
    {
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(HasGesture));
    }

    partial void OnIsRecordingChanged(bool value) => OnPropertyChanged(nameof(ButtonText));
}

/// <summary>
/// 设置：能改的东西一定会生效。做不了的（开机启动、托盘）就不放上来占位。
/// </summary>
public partial class SettingsViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;

    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };

    // Refresh 往控件里灌值时会触发属性变化，这时候不能反向保存。
    private bool _suppress;

    private readonly PluginHost _host;
    private readonly Dictionary<string, string> _pluginValues = new(StringComparer.OrdinalIgnoreCase);

    public SettingsViewModel(RadioRuntime runtime, PluginHost host)
    {
        _runtime = runtime;
        _host = host;
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            Persist();
        };

        // 插件中心装了或卸了样式包，这里的下拉要立刻跟上。
        _host.Changed += OnPluginHostChanged;

        // 插件自己写了设置（频谱上点锁定、右键开关背景框），把控件同步成实际状态。
        _host.SettingChanged += OnExternalPluginSettingChanged;

        // 切歌或停播导致封面主色变化时，实时刷新外观页的接管状态与色点预览。
        App.ThemeChanged += OnAppThemeChanged;
    }

    private void OnAppThemeChanged() =>
        Application.Current?.Dispatcher.BeginInvoke(NotifyCoverAccentStatusChanged);

    public string DataFolder => AppPaths.Root;
    public string LogFolder => AppPaths.LogDirectory;
    public string DatabasePath => AppPaths.DatabasePath;

    [ObservableProperty] private bool _enableVsr;
    [ObservableProperty] private bool _enableIntelVsr;
    [ObservableProperty] private bool _enableFsr;
    [ObservableProperty] private bool _enableAnime4K;
    [ObservableProperty] private bool _enableRtxHdr;
    [ObservableProperty] private bool _enableNis;
    [ObservableProperty] private bool _enableDeband;

    public bool SupportsNvidiaVsr => GpuCapabilities.Current.SupportsNvidiaVsr;
    public bool SupportsNvidiaRtxHdr => GpuCapabilities.Current.SupportsNvidiaRtxHdr;
    public bool SupportsIntelVsr => GpuCapabilities.Current.SupportsIntelVsr;
    [ObservableProperty] private int _wallpaperMonitor;
    [ObservableProperty] private bool _autoSwitch = true;
    [ObservableProperty] private double _threshold = 0.7;
    [ObservableProperty] private int _cooldown = 20;
    [ObservableProperty] private bool _monitorOnStartup = true;
    [ObservableProperty] private bool _usePlaybackSupplement = true;
    [ObservableProperty] private bool _enhanceCoverArtwork = true;
    [ObservableProperty] private PluginMirror _mirror = PluginMirror.GitHub;

    /// <summary>接在这台机器上的显示器，0 是主屏。插拔显示器后 Refresh 会重建。</summary>
    [ObservableProperty] private IReadOnlyList<MonitorBounds> _wallpaperMonitors = Monitors.All();

    public bool HasMultipleMonitors => WallpaperMonitors.Count > 1;

    /// <summary>下载目录。空着就用数据目录下的 videos，界面上照实显示。</summary>
    [ObservableProperty] private string _downloadDirectory = string.Empty;

    [ObservableProperty] private bool _cleanUnusedVideos = true;

    /// <summary>任务栏缩略图显示正在播的封面。</summary>
    [ObservableProperty] private bool _taskbarCover = true;

    /// <summary>检测到前台全屏应用或游戏时自动暂停壁纸。</summary>
    [ObservableProperty] private bool _pauseOnFullscreen = true;

    /// <summary>切歌灵动岛通知开关、位置、悬停行为、停留时长、多屏与全屏显示。</summary>
    [ObservableProperty] private bool _trackToastEnabled = true;
    [ObservableProperty] private double _trackToastDurationSeconds = 4.0;
    [ObservableProperty] private TrackToastPosition _trackToastPosition = TrackToastPosition.TopCenter;
    [ObservableProperty] private TrackToastHoverModeOption _selectedTrackToastHoverMode = new(TrackToastHoverMode.ShowControls, "切换为播控按钮");
    [ObservableProperty] private bool _trackToastShowInFullscreen;
    [ObservableProperty] private ObservableCollection<ToastMonitorOption> _toastMonitors = [];
    [ObservableProperty] private bool _ignoreBrowserSmtc = true;
    [ObservableProperty] private bool _telemetryEnabled = true;

    public IReadOnlyList<double> TrackToastDurations { get; } = [2, 3, 4, 5, 6, 8];

    public IReadOnlyList<TrackToastHoverModeOption> TrackToastHoverModes { get; } =
    [
        new(TrackToastHoverMode.ShowControls, "切换为播控按钮"),
        new(TrackToastHoverMode.PauseOnly, "仅暂停倒计时")
    ];

    public string TrackToastPositionLabel => TrackToastPosition switch
    {
        TrackToastPosition.TopLeft => "左上角",
        TrackToastPosition.TopCenter => "顶部居中",
        TrackToastPosition.TopRight => "右上角",
        TrackToastPosition.BottomLeft => "左下角",
        TrackToastPosition.BottomCenter => "底部居中",
        TrackToastPosition.BottomRight => "右下角",
        _ => "顶部居中"
    };

    public bool IsToastTopLeft => TrackToastPosition == TrackToastPosition.TopLeft;
    public bool IsToastTopCenter => TrackToastPosition == TrackToastPosition.TopCenter;
    public bool IsToastTopRight => TrackToastPosition == TrackToastPosition.TopRight;
    public bool IsToastBottomLeft => TrackToastPosition == TrackToastPosition.BottomLeft;
    public bool IsToastBottomCenter => TrackToastPosition == TrackToastPosition.BottomCenter;
    public bool IsToastBottomRight => TrackToastPosition == TrackToastPosition.BottomRight;

    [RelayCommand]
    private void SelectToastPosition(TrackToastPosition position) => TrackToastPosition = position;

    [RelayCommand]
    private void PreviewTrackToast()
    {
        // 立刻把当前页面上的通知配置落盘，再按最新设置弹出真实预览。
        Persist();
        (Application.Current?.MainWindow?.DataContext as MainViewModel)?.PreviewTrackToast();
    }

    /// <summary>全局快捷键总开关。</summary>
    [ObservableProperty] private bool _hotkeysEnabled = true;

    /// <summary>全局快捷键列表。</summary>
    [ObservableProperty] private IReadOnlyList<HotkeyItemVm> _hotkeyItems = [];

    /// <summary>
    /// 开机自启动。真值在注册表里，不跟着 settings.json 走 ——
    /// 外面改过注册表，这里读到的就是最新的。
    /// </summary>
    public bool LaunchOnStartup
    {
        get => StartupRegistration.IsEnabled();
        set
        {
            if (value == StartupRegistration.IsEnabled()) return;

            StartupRegistration.Set(value);
            OnPropertyChanged();
        }
    }

    /// <summary>插件自带的设置项。没有插件或者插件不声明设置时就是空的。</summary>
    [ObservableProperty] private IReadOnlyList<PluginSettingsGroup> _pluginGroups = [];

    [ObservableProperty] private PluginSettingsGroup? _selectedPluginGroup;

    [ObservableProperty] private bool _hasPluginSettings;

    /// <summary>关于页显示的版本号，跟着 csproj 的 Version 走。</summary>
    public string AppVersion { get; } = ResolveVersion();

    public string AppTitle => "次元电台 Dimensional Radio";

    public string AppVersionText => $"v{AppVersion}";

    [ObservableProperty] private bool _isCheckingUpdate;

    [ObservableProperty] private bool _hasAvailableUpdate;

    private AppUpdateResult? _availableUpdate;
    private DateTime _lastSilentUpdateCheckUtc;
    private bool _isSilentCheckingUpdate;

    public string CheckUpdateButtonText => IsCheckingUpdate ? "正在检查…" : "检查更新";

    partial void OnIsCheckingUpdateChanged(bool value) => OnPropertyChanged(nameof(CheckUpdateButtonText));

    [ObservableProperty] private string _loadedPluginCountText = "0 个插件";

    /// <summary>
    /// <summary>开发者选项：跳过插件来源校验。开启要过两道高危确认，
    /// 改完立即重载插件；关掉不用确认，直接恢复严格校验。
    /// </summary>
    public bool AllowUnverifiedPlugins
    {
        get => _runtime.Settings.AllowUnverifiedPlugins;
        set
        {
            if (value == _runtime.Settings.AllowUnverifiedPlugins) return;

            if (value)
            {
                // 确认框的 owner 是当前的开发者窗口，弹出来就在最上面，不会被主窗口压住。
                Window? owner = Application.Current.Windows.OfType<Views.DeveloperWindow>().FirstOrDefault()
                    ?? Application.Current.MainWindow;

                var warned = Views.ConfirmWindow.Show(owner, "不校验插件来源",
                    "此为高危选择：开启后插件目录里的任何 DLL 都会被直接加载，不再校验来源和 MD5。\n请仅导入您信任的DLL，否则可能有安全风险。",
                    "仍然开启");
                if (!warned)
                {
                    OnPropertyChanged();
                    return;
                }

                var again = Views.ConfirmWindow.Show(owner, "再次确认",
                    "插件来源校验关闭后，放进目录的任何 DLL 都会被执行。确定要继续吗？",
                    "确定开启");
                if (!again)
                {
                    OnPropertyChanged();
                    return;
                }

                RadioLog.Warn("开发者选项：插件来源校验已关闭");
            }
            else
            {
                RadioLog.Info("开发者选项：插件来源校验已恢复");
            }

            var settings = _runtime.Settings.Clone();
            settings.AllowUnverifiedPlugins = value;
            _runtime.UpdateSettings(settings);
            OnPropertyChanged();

            // 立即重载，不用重启程序。
            _host.Reload();
        }
    }

    /// <summary>
    /// 开发者小窗里各插件贡献的项：插件声明 Category=Developer 的设置项。
    /// 每次开窗现收——插件卸载或重载后跟着变，插件不在项就不在。
    /// </summary>
    public IReadOnlyList<PluginSettingVm> DeveloperEntries { get; private set; } = [];

    private void ReloadDeveloperEntries()
    {
        var entries = new List<PluginSettingVm>();
        foreach (var plugin in _host.Loaded)
        {
            foreach (var setting in plugin.Settings.Where(s => s.Category == PluginSettingCategory.Developer))
            {
                var value = _runtime.Settings.GetPluginValue(plugin.Id, setting.Key, setting.DefaultValue);
                entries.Add(new PluginSettingVm(setting, value,
                    v => ApplyDeveloperSetting(plugin.Id, setting.Key, v)));
            }
        }

        DeveloperEntries = entries;
    }

    /// <summary>开发者小窗改值：走设置页同一条落盘链，桌面面板改完当场重摆。</summary>
    private void ApplyDeveloperSetting(string pluginId, string key, string value)
    {
        // 快照同步：Persist 是拿 _pluginValues 整表覆盖落盘的，不进快照下一笔保存就冲回旧值。
        _pluginValues[$"{pluginId}.{key}"] = value;
        _runtime.Settings.SetPluginValue(pluginId, key, value);
        ScheduleSave();

        foreach (var panel in _host.DesktopPanels.Where(panel => panel.Id == pluginId))
        {
            try
            {
                panel.RefreshPanel();
            }
            catch (Exception exception)
            {
                RadioLog.Warn("桌面面板重摆失败", exception);
            }
        }
    }

    /// <summary>关于页连点五次开发者名字进开发者选项，不写在界面上。</summary>
    public void TapDeveloper()
    {
        if (++_developerTaps < 5) return;

        _developerTaps = 0;

        ReloadDeveloperEntries();
        var window = new DeveloperWindow { DataContext = this };
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    private int _developerTaps;

    private static readonly ColorSchemeOption ImportThemeTile = ColorSchemeOption.CreateImportTile();

    [ObservableProperty] private IReadOnlyList<ColorSchemeOption> _colorSchemes = BuiltInSchemes;
    [ObservableProperty] private IReadOnlyList<ColorSchemeOption> _builtInColorSchemes = BuiltInSchemes;
    [ObservableProperty] private IReadOnlyList<ColorSchemeOption> _themePackages = [];
    [ObservableProperty] private string _appearanceNotice = string.Empty;

    /// <summary>外观页样式包网格数据源：所有已安装样式包 + 永远排在最后的「+ 导入本地样式包」卡片。</summary>
    public IReadOnlyList<ColorSchemeOption> ThemePackageTiles => [.. ThemePackages, ImportThemeTile];

    public bool HasAppearanceNotice => !string.IsNullOrWhiteSpace(AppearanceNotice);
    partial void OnAppearanceNoticeChanged(string value) => OnPropertyChanged(nameof(HasAppearanceNotice));

    partial void OnThemePackagesChanged(IReadOnlyList<ColorSchemeOption> value) =>
        OnPropertyChanged(nameof(ThemePackageTiles));

    /// <summary>内置配色全部来自 Assets/palettes 目录，这里转成外观页的配色预览卡。</summary>
    private static readonly ColorSchemeOption[] BuiltInSchemes = PaletteCatalog.All
        .Select(palette => new ColorSchemeOption(
            palette.Id,
            palette.Label,
            PaletteCatalog.BrushOf(palette, "BgBrush"),
            PaletteCatalog.BrushOf(palette, "PanelBrush"),
            PaletteCatalog.BrushOf(palette, "AccentBrush"),
            PaletteCatalog.BrushOf(palette, "TextBrush")))
        .ToArray();

    [ObservableProperty] private string _colorScheme = "Dark";
    [ObservableProperty] private bool _followCoverAccent;
    [ObservableProperty] private bool _nowPlayingSpectrumFollowCover = true;

    public bool ShowCoverAccentStatus => FollowCoverAccent;
    public bool HasActiveCoverAccent => FollowCoverAccent && !string.IsNullOrWhiteSpace(App.ActiveCoverAccentHex);
    public string CoverAccentStatusText => HasActiveCoverAccent ? "强调色已由封面接管" : "未播放 · 使用所选方案";

    public Brush? ActiveCoverAccentBrush
    {
        get
        {
            var hex = App.ActiveCoverAccentHex;
            if (!FollowCoverAccent || string.IsNullOrWhiteSpace(hex)) return null;
            if (ColorConverter.ConvertFromString(hex) is not Color color) return null;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }

    private void NotifyCoverAccentStatusChanged()
    {
        OnPropertyChanged(nameof(ShowCoverAccentStatus));
        OnPropertyChanged(nameof(HasActiveCoverAccent));
        OnPropertyChanged(nameof(CoverAccentStatusText));
        OnPropertyChanged(nameof(ActiveCoverAccentBrush));
    }

    [RelayCommand]
    private void SelectColorScheme(ColorSchemeOption? option)
    {
        if (option is null || string.Equals(ColorScheme, option.Id, StringComparison.OrdinalIgnoreCase)) return;
        ColorScheme = option.Id;
    }

    public event EventHandler? OpenThemeStoreRequested;

    [RelayCommand]
    private void OpenThemeStore() => OpenThemeStoreRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenThemeGuide() =>
        Shell.OpenUrl("https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/themes/README.md");

    [RelayCommand]
    private void ImportLocalThemePackage()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择本地样式包",
            Filter = "样式包 (*.zip)|*.zip"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var id = Path.GetFileNameWithoutExtension(dialog.FileName);
            var installed = new ThemePackageStore().Install(dialog.FileName, id);
            ReloadColorSchemes();
            ColorScheme = $"theme:{installed.Id}";
            AppearanceNotice = $"已导入并应用「{installed.Name}」";
        }
        catch (ThemePackageException exception)
        {
            AppearanceNotice = exception.Message;
        }
    }

    public IReadOnlyList<MirrorOption> Mirrors { get; } =
        PluginCatalog.AllMirrors
            .Select(m => new MirrorOption(m, PluginCatalog.GetDisplayName(m)))
            .ToArray();

    [ObservableProperty] private bool _isProbingMirrors;
    [ObservableProperty] private string _mirrorProbeStatus = string.Empty;

    public bool CanProbeMirrors => !IsProbingMirrors;
    public bool HasMirrorProbeStatus => !string.IsNullOrWhiteSpace(MirrorProbeStatus);
    public string ProbeMirrorsButtonText => IsProbingMirrors ? "测速中…" : "测速";

    partial void OnIsProbingMirrorsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanProbeMirrors));
        OnPropertyChanged(nameof(ProbeMirrorsButtonText));
    }

    partial void OnMirrorProbeStatusChanged(string value) => OnPropertyChanged(nameof(HasMirrorProbeStatus));

    [RelayCommand]
    private async Task ProbeMirrorsAsync()
    {
        if (IsProbingMirrors) return;
        IsProbingMirrors = true;
        MirrorProbeStatus = "正在测速仓库线路…";

        try
        {
            var results = await PluginCatalog.ProbeAllMirrorsAsync();
            var current = Mirror;
            var fastest = results
                .Where(r => r.Reachable)
                .OrderBy(r => r.LatencyMs)
                .FirstOrDefault();

            foreach (var option in Mirrors)
            {
                var baseName = PluginCatalog.GetDisplayName(option.Value);
                var probe = results.FirstOrDefault(r => r.Mirror == option.Value);
                option.Label = probe is null
                    ? baseName
                    : probe.Reachable ? $"{baseName} · {probe.LatencyMs} ms" : $"{baseName} · 超时";
            }

            if (fastest is not null)
            {
                Mirror = fastest.Mirror;
                var name = PluginCatalog.GetDisplayName(fastest.Mirror);
                MirrorProbeStatus = fastest.Mirror == current
                    ? $"当前已是最佳线路（{name} · {fastest.LatencyMs} ms）"
                    : $"已切换至最快线路（{name} · {fastest.LatencyMs} ms）";
            }
            else
            {
                MirrorProbeStatus = "线路测速超时，可稍后重试或手动切换";
            }
        }
        finally
        {
            IsProbingMirrors = false;
        }
    }

    [ObservableProperty] private string _thresholdText = "70%";
    [ObservableProperty] private bool _canStartMonitoring;

    // 设置页顶部分区导航：常规 / 壁纸 / 外观 / 通知 / 插件 / 快捷键 / 空间 / 关于
    [ObservableProperty] private bool _showGeneralTab = true;
    [ObservableProperty] private bool _showWallpaperTab;
    [ObservableProperty] private bool _showAppearanceTab;
    [ObservableProperty] private bool _showNotificationTab;
    [ObservableProperty] private bool _showPluginsTab;
    [ObservableProperty] private bool _showHotkeysTab;
    [ObservableProperty] private bool _showStorageTab;
    [ObservableProperty] private bool _showAboutTab;

    public event EventHandler? OpenPluginCenterRequested;

    // 空间占用统计与清理状态
    [ObservableProperty] private string _storageTotalText = "—";
    [ObservableProperty] private string _storageCleanableText = "暂无可清理项";
    [ObservableProperty] private bool _hasCleanableStorage;
    [ObservableProperty] private bool _isScanningStorage;
    [ObservableProperty] private string _storageActionNotice = string.Empty;
    public bool HasStorageActionNotice => !string.IsNullOrWhiteSpace(StorageActionNotice);
    partial void OnStorageActionNoticeChanged(string value) => OnPropertyChanged(nameof(HasStorageActionNotice));
    [ObservableProperty] private IReadOnlyList<StorageCategoryVm> _storageCategories = [];
    [ObservableProperty] private IReadOnlyList<StorageRingSegment> _storageRingSegments = [];

    [RelayCommand]
    private void SelectGeneral()
    {
        ShowGeneralTab = true;
        ShowWallpaperTab = false;
        ShowAppearanceTab = false;
        ShowNotificationTab = false;
        ShowPluginsTab = false;
        ShowHotkeysTab = false;
        ShowStorageTab = false;
        ShowAboutTab = false;
    }

    [RelayCommand]
    private void SelectWallpaper()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = true;
        ShowAppearanceTab = false;
        ShowNotificationTab = false;
        ShowPluginsTab = false;
        ShowHotkeysTab = false;
        ShowStorageTab = false;
        ShowAboutTab = false;
    }

    private Views.QualityCompareWindow? _qualityCompareWindow;

    [RelayCommand]
    private async Task OpenQualityCompareAsync()
    {
        if (_qualityCompareWindow is { IsLoaded: true })
        {
            if (_qualityCompareWindow.WindowState == WindowState.Minimized)
                _qualityCompareWindow.WindowState = WindowState.Normal;
            _qualityCompareWindow.Activate();
            return;
        }

        // 等上一扇对比窗的 libmpv 在销毁句柄前彻底释放完毕，避免重开时撞上未退出的 D3D11 实例。
        await Views.QualityCompareWindow.WaitPendingCleanupAsync();

        var window = new Views.QualityCompareWindow(_runtime, ApplyQualityFromCompare)
        {
            Owner = Application.Current.MainWindow
        };
        window.Closed += (_, _) => _qualityCompareWindow = null;
        _qualityCompareWindow = window;
        window.Show();
    }

    private void ApplyQualityFromCompare(MpvQualityOptions quality)
    {
        _suppress = true;
        EnableVsr = quality.EnableVsr;
        EnableIntelVsr = quality.EnableIntelVsr;
        EnableFsr = quality.EnableFsr;
        EnableAnime4K = quality.EnableAnime4K;
        EnableRtxHdr = quality.EnableRtxHdr;
        EnableNis = quality.EnableNis;
        EnableDeband = quality.EnableDeband;
        _suppress = false;
        ScheduleSave();
    }

    [RelayCommand]
    private void SelectAppearance()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = false;
        ShowAppearanceTab = true;
        ShowNotificationTab = false;
        ShowPluginsTab = false;
        ShowHotkeysTab = false;
        ShowStorageTab = false;
        ShowAboutTab = false;
    }

    [RelayCommand]
    private void SelectNotification()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = false;
        ShowAppearanceTab = false;
        ShowNotificationTab = true;
        ShowPluginsTab = false;
        ShowHotkeysTab = false;
        ShowStorageTab = false;
        ShowAboutTab = false;
    }

    [RelayCommand]
    private void SelectPlugins()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = false;
        ShowAppearanceTab = false;
        ShowNotificationTab = false;
        ShowPluginsTab = true;
        ShowHotkeysTab = false;
        ShowStorageTab = false;
        ShowAboutTab = false;
    }

    [RelayCommand]
    private void SelectHotkeys()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = false;
        ShowAppearanceTab = false;
        ShowNotificationTab = false;
        ShowPluginsTab = false;
        ShowHotkeysTab = true;
        ShowStorageTab = false;
        ShowAboutTab = false;
    }

    [RelayCommand]
    private void SelectStorage()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = false;
        ShowAppearanceTab = false;
        ShowNotificationTab = false;
        ShowPluginsTab = false;
        ShowHotkeysTab = false;
        ShowStorageTab = true;
        ShowAboutTab = false;
        _ = RefreshStorageAsync();
    }

    [RelayCommand]
    private void SelectAbout()
    {
        ShowGeneralTab = false;
        ShowWallpaperTab = false;
        ShowAppearanceTab = false;
        ShowNotificationTab = false;
        ShowPluginsTab = false;
        ShowHotkeysTab = false;
        ShowStorageTab = false;
        ShowAboutTab = true;
    }

    [RelayCommand]
    private async Task RefreshStorageAsync()
    {
        if (IsScanningStorage) return;
        IsScanningStorage = true;

        try
        {
            var snapshot = await Task.Run(() => StorageAnalyzer.Scan(_runtime));
            StorageTotalText = StorageCategoryVm.FormatBytes(snapshot.TotalBytes);
            HasCleanableStorage = snapshot.CleanableBytes > 0;
            StorageCleanableText = snapshot.CleanableBytes > 0
                ? $"可释放 {StorageCategoryVm.FormatBytes(snapshot.CleanableBytes)}"
                : "暂无可清理项";
            StorageCategories = snapshot.Categories;
            StorageRingSegments = snapshot.Segments;
        }
        finally
        {
            IsScanningStorage = false;
        }
    }

    [RelayCommand]
    private async Task StorageCategoryActionAsync(StorageCategoryVm? category)
    {
        if (category is null || !category.HasAction) return;

        if (category.Id == StorageAnalyzer.CategoryRuntime)
        {
            OpenPluginCenterRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (category.Id == StorageAnalyzer.CategoryVideos)
        {
            var window = new VideoManagerWindow(_runtime, _host);
            if (Application.Current.MainWindow is { } owner) window.Owner = owner;
            window.ShowDialog();
            if (window.HasChanges) await RefreshStorageAsync();
            return;
        }

        if (IsScanningStorage) return;
        IsScanningStorage = true;

        try
        {
            var freed = await Task.Run(() => StorageAnalyzer.CleanCategory(_runtime, category.Id));
            StorageActionNotice = freed > 0
                ? $"已清理「{category.Name}」，释放 {StorageCategoryVm.FormatBytes(freed)}"
                : $"「{category.Name}」没有可删除的文件";
        }
        finally
        {
            IsScanningStorage = false;
        }

        await RefreshStorageAsync();
    }

    [RelayCommand]
    private async Task CleanAllStorageAsync()
    {
        if (!HasCleanableStorage || IsScanningStorage) return;
        IsScanningStorage = true;

        try
        {
            var freed = await Task.Run(() => StorageAnalyzer.CleanAll(_runtime));
            StorageActionNotice = freed > 0
                ? $"已清理全部可清理项，共释放 {StorageCategoryVm.FormatBytes(freed)}"
                : "没有可删除的文件";
        }
        finally
        {
            IsScanningStorage = false;
        }

        await RefreshStorageAsync();
    }

    public void UpdateHotkey(HotkeyItemVm item, string gesture)
    {
        item.IsRecording = false;
        item.Gesture = gesture;
        ApplyAndSaveHotkeys();
    }

    [RelayCommand]
    private void ClearHotkey(HotkeyItemVm item)
    {
        item.IsRecording = false;
        item.Gesture = string.Empty;
        ApplyAndSaveHotkeys();
    }

    [RelayCommand]
    private void ResetHotkeys()
    {
        foreach (var item in HotkeyItems)
        {
            item.IsRecording = false;
            item.Gesture = item.DefaultGesture;
        }

        ApplyAndSaveHotkeys();
    }

    private void ApplyAndSaveHotkeys()
    {
        var map = HotkeyItems.ToDictionary(item => item.Id, item => item.Gesture, StringComparer.OrdinalIgnoreCase);
        var failed = App.Hotkeys?.Apply(HotkeysEnabled, map);
        foreach (var item in HotkeyItems)
            item.IsConflict = HotkeysEnabled && failed is not null && failed.Contains(item.Id);

        ScheduleSave();
    }

    partial void OnHotkeysEnabledChanged(bool value)
    {
        if (_suppress) return;
        ApplyAndSaveHotkeys();
    }

    [RelayCommand]
    private void SelectPluginGroup(PluginSettingsGroup group) => SelectedPluginGroup = group;

    partial void OnSelectedPluginGroupChanged(PluginSettingsGroup? value)
    {
        foreach (var group in PluginGroups)
            group.IsSelected = ReferenceEquals(group, value);
    }

    /// <summary>从插件中心点齿轮跳过来时，切到「插件」分区并选中目标插件。</summary>
    public void FocusPlugin(string pluginId)
    {
        SelectPlugins();
        var match = PluginGroups.FirstOrDefault(g => string.Equals(g.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (match is not null) SelectedPluginGroup = match;
    }

    [RelayCommand]
    private void StartMonitoring()
    {
        _runtime.StartMonitoring();
        CanStartMonitoring = !_runtime.IsMonitoring;
    }

    /// <summary>改一下就存一下。拖动滑块时连续变化，用 350 毫秒的间隔合并，避免反复写文件。</summary>
    private void ScheduleSave()
    {
        if (_suppress) return;

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Persist()
    {
        if (_suppress) return;
        if (Cooldown < 0) Cooldown = 0;

        // 拿起当前设置拷一份再改。整份替换的话，这里没列的字段
        // （比如预览播放器的音量）会被当成默认值一起写回去。
        var settings = _runtime.Settings.Clone();

        settings.EnableVsr = EnableVsr;
        settings.EnableIntelVsr = EnableIntelVsr;
        settings.EnableFsr = EnableFsr;
        settings.EnableAnime4K = EnableAnime4K;
        settings.EnableRtxHdr = EnableRtxHdr;
        settings.EnableNis = EnableNis;
        settings.EnableDeband = EnableDeband;
        settings.WallpaperMonitor = WallpaperMonitor;
        settings.AutoSwitchEnabled = AutoSwitch;
        settings.ConfidenceThreshold = Math.Clamp(Threshold, 0.5, 1.0);
        settings.CooldownSeconds = Cooldown;
        settings.MonitorOnStartup = MonitorOnStartup;
        settings.UsePlaybackSupplement = UsePlaybackSupplement;
        settings.EnhanceCoverArtwork = EnhanceCoverArtwork;
        settings.PluginMirror = Mirror;
        settings.ColorScheme = ColorScheme;
        settings.FollowCoverAccent = FollowCoverAccent;
        settings.NowPlayingSpectrumFollowCover = NowPlayingSpectrumFollowCover;
        settings.DownloadDirectory = DownloadDirectory.Trim();
        settings.CleanUnusedVideos = CleanUnusedVideos;
        settings.TaskbarCover = TaskbarCover;
        settings.PauseOnFullscreen = PauseOnFullscreen;
        settings.TrackToastEnabled = TrackToastEnabled;
        settings.TrackToastDurationSeconds = TrackToastDurationSeconds;
        settings.TrackToastPosition = TrackToastPosition;
        settings.TrackToastHoverMode = SelectedTrackToastHoverMode?.Value ?? TrackToastHoverMode.ShowControls;
        settings.TrackToastShowInFullscreen = TrackToastShowInFullscreen;
        var selectedMonitors = ToastMonitors.Where(m => m.IsSelected).Select(m => m.Index).ToList();
        settings.TrackToastMonitors = selectedMonitors.Count > 0 ? selectedMonitors : [0];
        settings.IgnoreBrowserSmtc = IgnoreBrowserSmtc;
        settings.TelemetryEnabled = TelemetryEnabled;
        settings.HotkeysEnabled = HotkeysEnabled;
        settings.Hotkeys = HotkeyItems.ToDictionary(item => item.Id, item => item.Gesture, StringComparer.OrdinalIgnoreCase);
        settings.PluginValues = new Dictionary<string, string>(_pluginValues, StringComparer.OrdinalIgnoreCase);

        _runtime.UpdateSettings(settings);

        RadioLog.Info($"设置已保存：自动切换={AutoSwitch} 冷却={Cooldown} 配色={ColorScheme} 阈值={Threshold:P0}");
    }

    /// <summary>挑壁纸下载目录。选完就存，已经下好的文件不搬。</summary>
    [RelayCommand]
    private void BrowseDownloadDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选壁纸下载目录",
            InitialDirectory = _runtime.Settings.VideoDirectory
        };

        if (dialog.ShowDialog() != true) return;

        DownloadDirectory = dialog.FolderName;
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenInExplorer(AppPaths.Root);

    [RelayCommand]
    private void OpenLogFolder() => OpenInExplorer(AppPaths.LogDirectory);

    public void Refresh()
    {
        _suppress = true;

        var settings = _runtime.Settings;

        EnableVsr = settings.EnableVsr;
        EnableIntelVsr = settings.EnableIntelVsr;
        EnableFsr = settings.EnableFsr;
        EnableAnime4K = settings.EnableAnime4K;
        EnableRtxHdr = settings.EnableRtxHdr;
        EnableNis = settings.EnableNis;
        EnableDeband = settings.EnableDeband;

        // 显示器可能拔了或者插了新的，重建列表；存的编号对不上就退回主屏。
        WallpaperMonitors = Monitors.All();
        WallpaperMonitor = settings.WallpaperMonitor;
        if (WallpaperMonitors.All(monitor => monitor.Index != WallpaperMonitor)) WallpaperMonitor = 0;

        AutoSwitch = settings.AutoSwitchEnabled;
        Threshold = settings.ConfidenceThreshold;
        Cooldown = settings.CooldownSeconds;
        MonitorOnStartup = settings.MonitorOnStartup;
        UsePlaybackSupplement = settings.UsePlaybackSupplement;
        EnhanceCoverArtwork = settings.EnhanceCoverArtwork;
        Mirror = settings.PluginMirror;
        ColorScheme = settings.ColorScheme;
        FollowCoverAccent = settings.FollowCoverAccent;
        NowPlayingSpectrumFollowCover = settings.NowPlayingSpectrumFollowCover;
        DownloadDirectory = settings.DownloadDirectory;
        CleanUnusedVideos = settings.CleanUnusedVideos;
        TaskbarCover = settings.TaskbarCover;
        PauseOnFullscreen = settings.PauseOnFullscreen;
        TrackToastEnabled = settings.TrackToastEnabled;
        TrackToastDurationSeconds = TrackToastDurations.Contains(settings.TrackToastDurationSeconds)
            ? settings.TrackToastDurationSeconds
            : 4.0;
        TrackToastPosition = settings.TrackToastPosition;
        SelectedTrackToastHoverMode = TrackToastHoverModes.FirstOrDefault(m => m.Value == settings.TrackToastHoverMode)
            ?? TrackToastHoverModes[0];
        TrackToastShowInFullscreen = settings.TrackToastShowInFullscreen;

        var configuredMonitors = settings.TrackToastMonitors.Count > 0
            ? settings.TrackToastMonitors.ToHashSet()
            : [0];
        ToastMonitors = new ObservableCollection<ToastMonitorOption>(
            WallpaperMonitors.Select(m => new ToastMonitorOption(
                m.Index, m.Label, configuredMonitors.Contains(m.Index), OnToastMonitorToggled)));
        IgnoreBrowserSmtc = settings.IgnoreBrowserSmtc;
        TelemetryEnabled = settings.TelemetryEnabled;
        HotkeysEnabled = settings.HotkeysEnabled;

        var failedHotkeys = App.Hotkeys?.FailedIds;
        HotkeyItems = GlobalHotkeyManager.Definitions
            .Select(def =>
            {
                var gesture = settings.Hotkeys.TryGetValue(def.Id, out var stored) ? stored : def.DefaultGesture;
                var conflict = settings.HotkeysEnabled && failedHotkeys is not null && failedHotkeys.Contains(def.Id);
                return new HotkeyItemVm(def.Id, def.Label, def.DefaultGesture, gesture, conflict);
            })
            .ToArray();

        // 注册表可能被外面动过，每次进来重新读一遍。
        OnPropertyChanged(nameof(LaunchOnStartup));
        ReloadColorSchemes();

        // 设置里存的那套配色可能已经不在了（比如拆成样式包还没装），先退回默认，退出 suppress 后再应用。
        if (ColorSchemes.All(option => option.Id != ColorScheme)) ColorScheme = DefaultColorScheme;

        CanStartMonitoring = !_runtime.IsMonitoring;

        _pluginValues.Clear();
        foreach (var (key, value) in settings.PluginValues) _pluginValues[key] = value;
        ReloadPluginSettings();

        _suppress = false;

        // 上面兜过底就把默认写回去，下次启动不用再兜一次。
        if (ColorScheme != settings.ColorScheme)
        {
            App.ApplyColorScheme(ColorScheme);
            ScheduleSave();
        }
    }

    /// <summary>把每个插件的设置项包成界面对象。初始值直接从存储里取，没存过就用插件声明的默认值。</summary>
    private void ReloadPluginSettings()
    {
        var groups = new List<PluginSettingsGroup>();

        foreach (var plugin in _host.Loaded)
        {
            var items = plugin.Settings
                .Select(setting =>
                {
                    var key = $"{plugin.Id}.{setting.Key}";
                    var value = _pluginValues.TryGetValue(key, out var stored) ? stored : setting.DefaultValue;
                    return new PluginSettingVm(setting, value, v => OnPluginValueChanged(plugin.Id, setting.Key, v));
                })
                .ToArray();

            // 所有插件均允许在标题行停用/启用：插件自己声明了 enabled 就用它的，没声明就由宿主补一个默认开启的总开关。
            var gate = items.FirstOrDefault(item =>
                item.Setting.Key == "enabled" && item.Setting.Type == PluginSettingType.Flag);
            if (gate is null)
            {
                var enabledValue = _pluginValues.TryGetValue($"{plugin.Id}.enabled", out var stored) ? stored : "1";
                gate = new PluginSettingVm(
                    new PluginSetting("enabled", "启用", string.Empty, PluginSettingType.Flag, "1"),
                    enabledValue,
                    v => OnPluginValueChanged(plugin.Id, "enabled", v));
            }

            foreach (var item in items.Where(item => item != gate))
                item.SetControlEnabled(gate.Flag);

            // 条件显示项（如自定义调色板）：盯住「key=值」指向的主项，值对上才露出来。
            foreach (var item in items.Where(item => item.Setting.ShowWhen is not null))
            {
                var condition = item.Setting.ShowWhen!;
                var separator = condition.IndexOf('=');
                if (separator <= 0) continue;

                var master = items.FirstOrDefault(candidate => candidate.Setting.Key == condition[..separator]);
                if (master is not null) item.BindVisibility(master, condition[(separator + 1)..]);
            }

            // 门禁开关（enabled）提上插件标题行直出，不进正文重复渲染。
            var bodyItems = gate is null ? items : items.Where(item => item != gate).ToArray();
            var sections = Sections(bodyItems);
            if (gate is null && sections.Count == 0) continue;

            var authorParts = new List<string>();
            var author = PluginHost.AuthorOf(plugin);
            var copyright = PluginHost.CopyrightOf(plugin);
            var license = PluginHost.LicenseOf(plugin);
            if (!string.IsNullOrWhiteSpace(author)) authorParts.Add(author);
            if (!string.IsNullOrWhiteSpace(copyright)) authorParts.Add(copyright);
            if (!string.IsNullOrWhiteSpace(license)) authorParts.Add(license);

            var legal = plugin as ILegalNoticePlugin;
            groups.Add(new PluginSettingsGroup(plugin.Id, plugin.Name, plugin.Version, sections,
                gate, plugin as ILoginPlugin, string.Join(" · ", authorParts), PluginHost.HomepageOf(plugin),
                PluginHost.FooterOf(plugin), legal?.TermsOfUse, legal?.PrivacyPolicy));
        }

        var previousId = SelectedPluginGroup?.Id;
        PluginGroups = groups;
        HasPluginSettings = groups.Count > 0;
        LoadedPluginCountText = $"{_host.Loaded.Count} 个插件";

        var next = previousId is not null
            ? groups.FirstOrDefault(g => string.Equals(g.Id, previousId, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedPluginGroup = next ?? groups.FirstOrDefault();
    }

    /// <summary>
    /// 按插件声明的组名把设置项聚成抽屉：相邻同名的一组，组下面那行说明取组里第一个填了的。
    /// 没填组的项也归一段，位置按它自己在声明里的序号走——"启用"这类门禁开关排在最前。
    /// 声明为开发者选项的项不进设置页，它们在开发者小窗（关于页彩蛋入口）里按插件分组渲染。
    /// </summary>
    private static List<PluginSettingsSection> Sections(PluginSettingVm[] items)
    {
        items = items.Where(item => item.Setting.Category != PluginSettingCategory.Developer).ToArray();
        var sections = new List<(int Order, PluginSettingsSection Section)>();

        for (var index = 0; index < items.Length; index++)
        {
            var group = items[index].Setting.Group;

            if (string.IsNullOrWhiteSpace(group)) continue;

            var start = index;
            var hint = items[index].Setting.GroupHint;
            var members = new List<PluginSettingVm>();

            while (index < items.Length && string.Equals(items[index].Setting.Group, group, StringComparison.Ordinal))
            {
                if (hint is null) hint = items[index].Setting.GroupHint;
                members.Add(items[index++]);
            }

            index--;
            sections.Add((start, new PluginSettingsSection(group, hint, members)));
        }

        var loose = items
            .Select((item, index) => (Item: item, Index: index))
            .Where(pair => string.IsNullOrWhiteSpace(pair.Item.Setting.Group))
            .ToArray();
        if (loose.Length > 0)
            sections.Add((loose[0].Index, new PluginSettingsSection(null, null, loose.Select(pair => pair.Item).ToArray())));

        return sections.OrderBy(pair => pair.Order).Select(pair => pair.Section).ToList();
    }

    /// <summary>扫码登录：弹窗轮询，成功后把凭据写回 cookie 设置项。</summary>
    [RelayCommand]
    private void BeginQrLogin(ILoginPlugin plugin)
    {
        var window = new QrLoginWindow(plugin, credential =>
        {
            if (string.IsNullOrEmpty(credential)) return;

            _pluginValues[$"{plugin.Id}.cookie"] = credential;
            ReloadPluginSettings();
            ScheduleSave();
        });

        if (System.Windows.Application.Current.MainWindow is { } owner) window.Owner = owner;

        window.ShowDialog();
    }

    private void OnPluginValueChanged(string pluginId, string key, string value)
    {
        if (_suppress) return;

        _pluginValues[$"{pluginId}.{key}"] = value;

        // 插件的 GetSetting 读的是运行时内存值，防抖落盘要等 350ms——
        // 这里先把内存值写进去，面板刷新才能拿到刚改的数。
        _runtime.Settings.SetPluginValue(pluginId, key, value);
        ScheduleSave();

        // "启用"开关变化时同步同插件其余项的可用状态，并通知宿主刷新各功能插件列表。
        if (key == "enabled")
        {
            var on = value is "1" or "true" or "True";
            foreach (var group in PluginGroups.Where(group => group.Id == pluginId))
                foreach (var section in group.Sections)
                    foreach (var item in section.Settings.Where(item => item.Setting.Key != "enabled"))
                        item.SetControlEnabled(on);

            _host.NotifyPluginsStateChanged();
        }

        // 桌面面板插件的开关和样式参数是即时生效的，存完就喊它们重摆。
        foreach (var panel in _host.DesktopPanels.Where(panel => panel.Id == pluginId))
        {
            try
            {
                panel.RefreshPanel();
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"桌面面板 {panel.Name} 应用设置失败", exception);
            }
        }
    }

    /// <summary>
    /// 插件自己写的设置（双击切彩蛋模式、频谱上点了锁定、右键开关背景框）：把控件刷成实际状态。
    /// 内存和落盘在插件写回那条链已经做完，这里只管界面，不再触发保存。
    /// 快照也要同步进这一份：Persist 是拿 _pluginValues 整表覆盖落盘的，插件写回的键
    /// 不进快照的话，下一笔任何设置保存都会把它冲回旧值——彩蛋模式被调概率顶回去就是这个坑。
    /// </summary>
    private void OnExternalPluginSettingChanged(string pluginId, string key, string value)
    {
        _pluginValues[$"{pluginId}.{key}"] = value;

        _suppress = true;
        try
        {
            foreach (var group in PluginGroups.Where(group => group.Id == pluginId))
            {
                if (group.EnabledGate is { } gate && gate.Setting.Key == key)
                    gate.Flag = value is "1" or "true" or "True";

                foreach (var section in group.Sections)
                    foreach (var item in section.Settings.Where(item => item.Setting.Key == key))
                    {
                        if (item.IsFlag) item.Flag = value is "1" or "true" or "True";
                        else if (item.IsChoice) item.Choice = value;
                        else item.Text = value;
                    }
            }
        }
        finally
        {
            _suppress = false;
        }
    }

    partial void OnThresholdChanged(double value)
    {
        ThresholdText = $"{value:P0}";
        ScheduleSave();
    }

    partial void OnEnableVsrChanged(bool value)
    {
        if (!_suppress && value)
        {
            if (EnableIntelVsr) EnableIntelVsr = false;
            if (EnableFsr) EnableFsr = false;
            if (EnableAnime4K) EnableAnime4K = false;
            if (EnableNis) EnableNis = false;
        }
        ScheduleSave();
    }

    partial void OnEnableIntelVsrChanged(bool value)
    {
        if (!_suppress && value)
        {
            if (EnableVsr) EnableVsr = false;
            if (EnableFsr) EnableFsr = false;
            if (EnableAnime4K) EnableAnime4K = false;
            if (EnableRtxHdr) EnableRtxHdr = false;
            if (EnableNis) EnableNis = false;
        }
        ScheduleSave();
    }

    partial void OnEnableFsrChanged(bool value)
    {
        if (!_suppress && value)
        {
            if (EnableVsr) EnableVsr = false;
            if (EnableIntelVsr) EnableIntelVsr = false;
            if (EnableAnime4K) EnableAnime4K = false;
            if (EnableNis) EnableNis = false;
        }
        ScheduleSave();
    }

    partial void OnEnableAnime4KChanged(bool value)
    {
        if (!_suppress && value)
        {
            if (EnableVsr) EnableVsr = false;
            if (EnableIntelVsr) EnableIntelVsr = false;
            if (EnableFsr) EnableFsr = false;
            if (EnableNis) EnableNis = false;
        }
        ScheduleSave();
    }

    partial void OnEnableRtxHdrChanged(bool value)
    {
        if (!_suppress && value && EnableIntelVsr) EnableIntelVsr = false;
        ScheduleSave();
    }

    partial void OnEnableNisChanged(bool value)
    {
        if (!_suppress && value)
        {
            if (EnableVsr) EnableVsr = false;
            if (EnableIntelVsr) EnableIntelVsr = false;
            if (EnableFsr) EnableFsr = false;
            if (EnableAnime4K) EnableAnime4K = false;
        }
        ScheduleSave();
    }

    partial void OnEnableDebandChanged(bool value) => ScheduleSave();
    partial void OnWallpaperMonitorChanged(int value) => ScheduleSave();
    partial void OnWallpaperMonitorsChanged(IReadOnlyList<MonitorBounds> value) =>
        OnPropertyChanged(nameof(HasMultipleMonitors));
    partial void OnDownloadDirectoryChanged(string value) => ScheduleSave();
    partial void OnCleanUnusedVideosChanged(bool value) => ScheduleSave();

partial void OnTaskbarCoverChanged(bool value)
{
    TaskbarThumbnail.SetEnabled(value);
    ScheduleSave();
}

partial void OnTrackToastEnabledChanged(bool value) => ScheduleSave();
partial void OnTrackToastDurationSecondsChanged(double value) => ScheduleSave();
partial void OnTrackToastPositionChanged(TrackToastPosition value)
{
    OnPropertyChanged(nameof(TrackToastPositionLabel));
    OnPropertyChanged(nameof(IsToastTopLeft));
    OnPropertyChanged(nameof(IsToastTopCenter));
    OnPropertyChanged(nameof(IsToastTopRight));
    OnPropertyChanged(nameof(IsToastBottomLeft));
    OnPropertyChanged(nameof(IsToastBottomCenter));
    OnPropertyChanged(nameof(IsToastBottomRight));
    ScheduleSave();
}
partial void OnSelectedTrackToastHoverModeChanged(TrackToastHoverModeOption value) => ScheduleSave();
partial void OnTrackToastShowInFullscreenChanged(bool value) => ScheduleSave();

private void OnToastMonitorToggled()
{
    if (_suppress) return;
    // 至少保留一块显示器被选中，若全部取消则自动勾选主屏。
    if (ToastMonitors.All(m => !m.IsSelected) && ToastMonitors.Count > 0)
    {
        ToastMonitors[0].IsSelected = true;
        return;
    }
    ScheduleSave();
}
    partial void OnIgnoreBrowserSmtcChanged(bool value) => ScheduleSave();
    partial void OnTelemetryEnabledChanged(bool value) => ScheduleSave();
    partial void OnPauseOnFullscreenChanged(bool value) => ScheduleSave();
    partial void OnAutoSwitchChanged(bool value) => ScheduleSave();
    partial void OnCooldownChanged(int value) => ScheduleSave();
    partial void OnMonitorOnStartupChanged(bool value) => ScheduleSave();
    partial void OnUsePlaybackSupplementChanged(bool value) => ScheduleSave();
    partial void OnEnhanceCoverArtworkChanged(bool value) => ScheduleSave();
    partial void OnMirrorChanged(PluginMirror value) => ScheduleSave();

    partial void OnColorSchemeChanged(string value)
    {
        SyncSelectedColorScheme(value);
        if (_suppress) return;

        // 配色是"点了就要看见"的，不等防抖；App.ApplyColorScheme 会自动广播给所有桌面组件。
        App.ApplyColorScheme(value);
        ScheduleSave();
    }

    partial void OnFollowCoverAccentChanged(bool value)
    {
        NotifyCoverAccentStatusChanged();
        if (_suppress) return;

        var playback = _runtime.State.Playback;
        var hex = value && playback.HasSession ? CoverAccentExtractor.ExtractHex(playback.Artwork) : null;
        App.SetCoverAccentOverride(hex);
        NotifyCoverAccentStatusChanged();
        Persist();
    }

    partial void OnNowPlayingSpectrumFollowCoverChanged(bool value)
    {
        if (_suppress) return;
        Persist();
    }

    private void SyncSelectedColorScheme(string activeId)
    {
        foreach (var option in ColorSchemes)
            option.IsSelected = string.Equals(option.Id, activeId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>内置那几套 + 装进来的样式包。样式包的 id 加 theme: 前缀，避免和内置撞名。</summary>
    private void ReloadColorSchemes()
    {
        var store = new ThemePackageStore();
        var installed = store.LoadAll();
        RadioLog.Info($"配色：内置 {BuiltInSchemes.Length} 套，样式包 {installed.Count} 个（目录 {store.Root}）");

        var allPackages = installed.Select(package => new ColorSchemeOption(
            $"theme:{package.Id}",
            package.Name,
            BrushFrom(package, "BgBrush", "#101116"),
            BrushFrom(package, "PanelBrush", "#191B23"),
            BrushFrom(package, "AccentBrush", "#8B9CF6"),
            BrushFrom(package, "TextBrush", "#F1F1F5"),
            package,
            LoadThemePreview(package.EffectivePreviewPath))).ToArray();

        // 纯配色样式包（不含背景图与自定义图标）自动归入「配色方案」区，带图/图标的归入「样式包」大卡区。
        BuiltInColorSchemes = [.. BuiltInSchemes, .. allPackages.Where(o => !o.Package!.IsRichTheme)];
        ThemePackages = allPackages.Where(o => o.Package!.IsRichTheme).ToArray();
        ColorSchemes = [.. BuiltInSchemes, .. allPackages];
        SyncSelectedColorScheme(ColorScheme);
    }

    private static ImageSource? LoadThemePreview(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = 360;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>样式包装卸之后刷新列表；当前选中那套要是被卸了，退回默认。</summary>
    private void OnPluginHostChanged() =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var current = ColorScheme;

            ReloadColorSchemes();

            if (ColorSchemes.Any(option => option.Id == current))
            {
                // 包被更新过就重新套一遍，不然界面上还是旧颜色。
                App.ApplyColorScheme(current);
                return;
            }

            RadioLog.Info($"配色「{current}」已经不在列表里，切回默认");
            ColorScheme = DefaultColorScheme;
        });

    private static string DefaultColorScheme => BuiltInSchemes[0].Id;

    /// <summary>样式包自己没声明的颜色取不到，就回退暗色默认色，保证预览卡完整。</summary>
    private static Brush BrushFrom(ThemePackage package, string key, string fallbackHex)
    {
        if (package.Colors.TryGetValue(key, out var value) && ColorConverter.ConvertFromString(value) is Color color)
            return new SolidColorBrush(color);

        return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallbackHex));
    }

    private static string ResolveVersion()
    {
        var assembly = typeof(SettingsViewModel).Assembly;

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational)) return informational.Split('+')[0];

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    /// <summary>打开插件声明的主页链接。</summary>
    [RelayCommand]
    private void OpenPluginHomepage(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url)) Shell.OpenUrl(url);
    }

    /// <summary>查看当前插件声明的使用协议。</summary>
    [RelayCommand]
    private void OpenPluginTerms(PluginSettingsGroup? group)
    {
        if (group is null || !group.HasTermsOfUse) return;
        var window = new Views.TextContentWindow($"「{group.Name}」使用协议", $"# {group.Name} · 使用协议\n\n{group.TermsOfUse}");
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    /// <summary>查看当前插件声明的隐私政策。</summary>
    [RelayCommand]
    private void OpenPluginPrivacy(PluginSettingsGroup? group)
    {
        if (group is null || !group.HasPrivacyPolicy) return;
        var window = new Views.TextContentWindow($"「{group.Name}」隐私政策", $"# {group.Name} · 隐私政策\n\n{group.PrivacyPolicy}");
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    /// <summary>设置页右上角实时搜索关键词。</summary>
    [ObservableProperty] private string _settingsSearchQuery = string.Empty;

    [ObservableProperty] private IReadOnlyList<SettingsSearchEntry> _searchResults = [];

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SettingsSearchQuery);
    public bool HasSearchResults => HasSearchQuery && SearchResults.Count > 0;
    public bool NoSearchResults => HasSearchQuery && SearchResults.Count == 0;

    partial void OnSettingsSearchQueryChanged(string value)
    {
        UpdateSearchResults();
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(NoSearchResults));
    }

    [RelayCommand]
    private void ClearSettingsSearch() => SettingsSearchQuery = string.Empty;

    [RelayCommand]
    private void NavigateSearchResult(SettingsSearchEntry? entry)
    {
        if (entry is null) return;
        SettingsSearchQuery = string.Empty;
        entry.Navigate();
    }

    private void UpdateSearchResults()
    {
        var raw = SettingsSearchQuery.Trim();
        if (raw.Length == 0)
        {
            SearchResults = [];
            return;
        }

        var tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = new List<SettingsSearchEntry>();

        bool Matches(params string?[] fields)
        {
            foreach (var token in tokens)
            {
                var found = false;
                foreach (var field in fields)
                {
                    if (!string.IsNullOrEmpty(field) &&
                        field.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return false;
            }
            return true;
        }

        // 1. 内置常规 / 快捷键 / 空间 / 关于入口
        var builtins = new SettingsSearchEntry[]
        {
            new("配色方案与样式包", "外观", "切换内置配色、样式包背景图与自定义导航图标，桌面组件同步生效", "主题 皮肤 颜色 深色 浅色 外观 图标 背景", SelectAppearance),
            new("强调色跟随音乐封面主色", "外观 · 动态配色", "程序强调色随当前播放歌曲封面主色自动变化", "封面 颜色 主题 强调色 动态 跟随", SelectAppearance),
            new("正在播放页频谱跟随封面主色", "外观 · 动态配色", "正在播放页底部实时频谱按歌曲封面主色着彩", "频谱 封面 颜色 正在播放", SelectAppearance),
            new("开机自动启动", "常规 · 系统", "随 Windows 登录自动启动", "自启 startup", SelectGeneral),
            new("任务栏缩略图显示封面", "常规 · 系统", "鼠标悬停任务栏图标时显示专辑封面", "封面 缩略图 taskbar", SelectGeneral),
            new("切歌通知与位置预览", "通知", "设置通知位置、悬停行为、停留时长、多显示器与即时预览", "灵动岛 气泡 toast 通知 动画 位置 悬停 多屏 预览", SelectNotification),
            new("壁纸播放与画质增强", "壁纸", "壁纸显示器、全屏暂停、RTX/Intel 视频超分、AMD FSR、Anime4K、SDR 转 HDR、NIS 锐化、画面去色带与画质对比", "mpv libmpv rtx intel amd fsr anime4k vsr hdr nis 锐化 去色带 deband 对比 1080p 全屏 暂停 壁纸 下载目录", SelectWallpaper),
            new("跟播与曲目识别", "常规 · 跟播与识别", "自动跟播、忽略浏览器 SMTC、匹配灵敏度与切歌过渡", "smtc 识别 阈值 灵敏度 浏览器 chrome edge firefox", SelectGeneral),
            new("仓库线路", "常规 · 网络", "切换插件与版本更新的仓库加速线路", "代理 镜像 github mirror 线路 加速", SelectGeneral),
            new("全局快捷键", "快捷键", "自定义播放控制、显隐歌词与壁纸暂停快捷键", "热键 hotkey 绑定 组合键", SelectHotkeys),
            new("存储空间与视频管理", "空间", "查看缓存占用、清理与按清晰度重下视频", "硬盘 清理 缓存 视频 下载 清晰度", SelectStorage),
            new("赞助我们", "关于", "支持次元电台持续开发", "打赏 支持 捐助 sponsor", () => { SelectAbout(); OpenSponsor(); }),
            new("检查更新", "关于", "检查 GitHub Releases 是否有新版本与更新亮点", "升级 新版本 update release", () => { SelectAbout(); _ = CheckForUpdateAsync(); }),
            new("更新日志", "关于", "查看 GitHub Releases 各版本更新亮点", "changelog 版本 历史 变更", () => { SelectAbout(); _ = OpenChangelogAsync(); }),
            new("致谢与版权 / 开源许可", "关于", "查看作者署名、插件版权与开源协议", "license notice 协议 版权 隐私", SelectAbout),
        new("欢迎引导", "关于", "重新查看首次启动欢迎页与使用引导", "onboarding welcome guide 欢迎 引导 新手 上手", SelectAbout),
        new("发送匿名使用统计", "常规", "启动时仅发送软件版本号、语言与匿名启动统计，可随时关闭", "telemetry analytics umami 统计 遥测 匿名", SelectGeneral),
        };

        foreach (var item in builtins)
        {
            if (Matches(item.Title, item.Category, item.Subtitle, item.Keywords))
                hits.Add(item);
        }

        // 2. 动态检索全部已加载插件及其每个设置项
        foreach (var group in PluginGroups)
        {
            if (Matches(group.Name, group.Id, group.AuthorLine))
            {
                var targetGroup = group;
                hits.Add(new SettingsSearchEntry(
                    group.Name,
                    $"插件 · v{group.Version}",
                    "打开该插件设置页",
                    group.Id,
                    () =>
                    {
                        SelectPlugins();
                        SelectedPluginGroup = targetGroup;
                    }));
            }

            foreach (var section in group.Sections)
            {
                foreach (var settingVm in section.Settings)
                {
                    var label = settingVm.Setting.Label;
                    var desc = settingVm.Setting.Description;
                    var secTitle = section.HasTitle ? section.Title : "";
                    if (!Matches(label, desc, group.Name, secTitle, settingVm.Setting.Key))
                        continue;

                    var targetGroup = group;
                    var targetSection = section;
                    hits.Add(new SettingsSearchEntry(
                        label,
                        string.IsNullOrEmpty(secTitle) ? $"插件 · {group.Name}" : $"插件 · {group.Name} / {secTitle}",
                        desc,
                        settingVm.Setting.Key,
                        () =>
                        {
                            SelectPlugins();
                            SelectedPluginGroup = targetGroup;
                            if (targetSection.HasTitle) targetSection.IsExpanded = true;
                        }));
                }
            }
        }

        SearchResults = hits.Take(24).ToArray();
    }

    /// <summary>进入设置页时静默检查一次新版本（5 分钟内不重复请求），发现未忽略的新版本时点亮关于页小红点。</summary>
    public async Task CheckUpdateSilentlyOnEnterAsync()
    {
        if (_isSilentCheckingUpdate || IsCheckingUpdate) return;
        if (DateTime.UtcNow - _lastSilentUpdateCheckUtc < TimeSpan.FromMinutes(5)) return;

        _isSilentCheckingUpdate = true;
        _lastSilentUpdateCheckUtc = DateTime.UtcNow;
        try
        {
            var result = await AppUpdateChecker.CheckAsync(AppVersion, _runtime.Settings.PluginMirror);
            if (result.Status == AppUpdateStatus.UpdateAvailable)
            {
                _availableUpdate = result;
                var ignored = _runtime.Settings.IgnoredUpdateVersion;
                HasAvailableUpdate = string.IsNullOrWhiteSpace(ignored)
                    || !string.Equals(ignored, result.LatestVersion, StringComparison.OrdinalIgnoreCase);
            }
            else if (result.Status == AppUpdateStatus.UpToDate)
            {
                _availableUpdate = null;
                HasAvailableUpdate = false;
            }
        }
        catch
        {
            // 静默检查失败不打扰用户。
        }
        finally
        {
            _isSilentCheckingUpdate = false;
        }
    }

    /// <summary>点击关于页版本号/小红点：已有新版本时直接弹出更新页，否则触发一次检查。</summary>
    [RelayCommand]
    private async Task OpenUpdatePageAsync()
    {
        if (_availableUpdate is { Status: AppUpdateStatus.UpdateAvailable } cached)
        {
            ShowUpdatePrompt(cached);
            return;
        }

        await CheckForUpdateAsync();
    }

    /// <summary>检查 GitHub Releases 最新版本（走「仓库线路」加速），已是最新或异常时弹出右下角气泡。</summary>
    [RelayCommand]
    private async Task CheckForUpdateAsync()
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;

        try
        {
            var result = await AppUpdateChecker.CheckAsync(AppVersion, _runtime.Settings.PluginMirror);
            _lastSilentUpdateCheckUtc = DateTime.UtcNow;

            switch (result.Status)
            {
                case AppUpdateStatus.UpdateAvailable:
                    _availableUpdate = result;
                    HasAvailableUpdate = true;
                    ShowUpdatePrompt(result);
                    break;

                case AppUpdateStatus.UpToDate:
                    _availableUpdate = null;
                    HasAvailableUpdate = false;
                    ShowCornerToast($"当前已是最新版本 v{AppVersion}");
                    break;

                default:
                    ShowCornerToast(result.ErrorMessage ?? "检查更新失败，请稍后重试");
                    break;
            }
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    private void ShowUpdatePrompt(AppUpdateResult result)
    {
        var markdown = $"# {result.Title}\n\n当前版本：`v{AppVersion}` → 最新版本：`v{result.LatestVersion}`\n\n{result.ReleaseNotes}";
        var choice = TextContentWindow.ShowUpdatePrompt(Application.Current.MainWindow, $"发现新版本 v{result.LatestVersion}", markdown);
        if (choice == UpdatePromptChoice.Download)
        {
            _ = App.DownloadAppUpdateAsync(result, _runtime.Settings.PluginMirror);
        }
        else if (choice == UpdatePromptChoice.IgnoreVersion && !string.IsNullOrWhiteSpace(result.LatestVersion))
        {
            var updated = _runtime.Settings.Clone();
            updated.IgnoredUpdateVersion = result.LatestVersion;
            _runtime.UpdateSettings(updated);
            HasAvailableUpdate = false;
            ShowCornerToast($"已忽略 v{result.LatestVersion} 更新提示");
        }
    }

    private bool _isLoadingChangelog;

    /// <summary>优先从 GitHub Releases 实时拉取更新日志（走「仓库线路」加速），离线或尚无 Release 时回退本地 CHANGELOG.md。</summary>
    [RelayCommand]
    private async Task OpenChangelogAsync()
    {
        if (_isLoadingChangelog) return;
        _isLoadingChangelog = true;
        ShowCornerToast("正在获取更新日志…");

        try
        {
            var remote = await AppUpdateChecker.FetchChangelogMarkdownAsync(AppVersion, _runtime.Settings.PluginMirror);

            if (!string.IsNullOrWhiteSpace(remote))
            {
                var window = new Views.TextContentWindow("更新日志", remote);
                if (Application.Current.MainWindow is { } owner) window.Owner = owner;
                window.ShowDialog();
                return;
            }

            ShowLocalText("更新日志", "CHANGELOG.md");
        }
        finally
        {
            _isLoadingChangelog = false;
        }
    }

    private static void ShowCornerToast(string message)
    {
        if (Application.Current?.MainWindow is MainWindow window)
            window.ShowToast(message);
    }

    /// <summary>打开主程序 GitHub 仓库主页。</summary>
    [RelayCommand]
    private void OpenGitHub() => Shell.OpenUrl("https://github.com/Gorden-86/DimensionalRadio");

    /// <summary>赞助我们弹窗。</summary>
    [RelayCommand]
    private void OpenSponsor()
    {
        var window = new Views.SponsorWindow();
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    /// <summary>致谢与版权：主程序版权、全部已加载插件作者与版权署名，以及后续赞助者扩展位。</summary>
    [RelayCommand]
    private void OpenCredits()
    {
        var window = new Views.CreditsWindow(_host.PluginCredits);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    /// <summary>开源许可：弹窗列出来，每项能跳到项目主页；插件带进来的库按插件分组列在下面。</summary>
    [RelayCommand]
    private void OpenNotices()
    {
        var window = new Views.OpenSourceWindow(_host.OpenSourceGroups);
        if (System.Windows.Application.Current.MainWindow is { } owner) window.Owner = owner;

        window.ShowDialog();
    }

    /// <summary>许可证弹窗：Apache-2.0 没有官方中文版，前面垫一段中文导读，法律文本保留英文原文。</summary>
    [RelayCommand]
    private void OpenLicense() => ShowLocalText("许可证", "LICENSE",
        "本程序以 Apache License 2.0 发行。简言之：可自由使用、修改和再分发，含商用；贡献者附带专利授权；协议不授予“次元电台”名称的使用权；软件按现状提供，不含担保。协议没有官方中文版，法律效力以下面这份英文原文为准。");

    [RelayCommand]
    private void OpenOnboarding()
    {
        var originalScheme = _runtime.Settings.ColorScheme;
        var window = new Views.OnboardingWindow(_runtime.Settings.Clone(), _runtime.UpdateSettings, isReopen: true);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        if (window.ShowDialog() == true)
        {
            Refresh();
        }
        else if (!string.Equals(_runtime.Settings.ColorScheme, originalScheme, StringComparison.OrdinalIgnoreCase))
        {
            App.ApplyColorScheme(originalScheme);
        }
    }

    [RelayCommand]
    private void OpenPrivacy()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "PRIVACY.md");
        if (!File.Exists(path))
        {
            ConfirmWindow.Alert(Application.Current.MainWindow, "打开失败", "没有找到 PRIVACY.md。");
            return;
        }

        var content = File.ReadAllText(path).TrimEnd();

        // 只拼接当前已加载且主动声明了隐私政策的插件；没装的插件绝不出现在主程序隐私政策里。
        var pluginPolicies = _host.PluginLegalNotices
            .Where(entry => !string.IsNullOrWhiteSpace(entry.PrivacyPolicy))
            .ToArray();

        if (pluginPolicies.Length > 0)
        {
            var sb = new System.Text.StringBuilder(content);
            sb.Append("\n\n---\n\n## 已安装插件的隐私政策\n");

            foreach (var entry in pluginPolicies)
            {
                var meta = string.IsNullOrWhiteSpace(entry.Author)
                    ? $"v{entry.Version}"
                    : $"v{entry.Version} · {entry.Author}";
                sb.Append($"\n### {entry.Name}（{meta}）\n\n");
                sb.Append(entry.PrivacyPolicy);
                sb.Append('\n');
            }

            content = sb.ToString();
        }

        var window = new Views.TextContentWindow("隐私政策", content);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    /// <summary>读程序目录里的文本文件弹窗展示，读不到给出提示，不再扔给系统默认打开方式。</summary>
    private static void ShowLocalText(string title, string fileName, string? intro = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fileName);

        if (!File.Exists(path))
        {
            ConfirmWindow.Alert(Application.Current.MainWindow, "打开失败", $"没有找到 {fileName}。");
            return;
        }

        var content = File.ReadAllText(path);
        if (intro is not null) content = intro + "\n\n---\n\n" + content;

        var window = new Views.TextContentWindow(title, content);
        if (System.Windows.Application.Current.MainWindow is { } owner) window.Owner = owner;

        window.ShowDialog();
    }

    private static void OpenInExplorer(string path) => Shell.OpenFolder(path);

}
