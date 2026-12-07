using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.ViewModels;

public sealed partial class NavEntry(string key, string label, string glyph, ObservableObject page) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Glyph { get; } = glyph;
    public ObservableObject Page { get; } = page;

    /// <summary>样式包提供的自定义导航图标；为空时回退默认字体图标。</summary>
    [ObservableProperty] private ImageSource? _customIcon;

    public bool HasCustomIcon => CustomIcon is not null;
    public bool ShowGlyph => CustomIcon is null;

    partial void OnCustomIconChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(ShowGlyph));
    }
}

/// <summary>
/// 主窗口的壳：导航、底部状态条，以及把运行时状态分发给各页面。
/// 状态只订阅一次、只分发一次，页面不各自去库里捞。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _plugins;
    private readonly DispatcherTimer _progressTimer;
    private byte[]? _lastArtworkBytes;

    // 播放状态就这两种颜色，画刷冻上复用，别每一拍都 new 一个。
    private static readonly Brush PlayingBrush = Frozen(Color.FromRgb(0x7B, 0xC4, 0x9A));
    private static readonly Brush PausedBrush = Frozen(Color.FromRgb(0x92, 0x95, 0xA3));
    private WallpaperConsoleWindow? _wallpaperConsole;
    private DesktopLyricsWindow? _desktopLyrics;
    private readonly Dictionary<int, TrackToastWindow> _trackToasts = new();
    private readonly LyricsBoard _lyricsBoard;
    private int _consoleSceneId;
    private string? _lastToastTrackKey;
    private bool _toastBootstrapped;

    public MainViewModel(RadioRuntime runtime, PluginHost pluginHost)
    {
        _runtime = runtime;
        _plugins = pluginHost;

        // 歌词数据和桌面歌词窗口分开持有：正在播放页的导入按钮不用等窗口创建就能送词进去。
        _lyricsBoard = new LyricsBoard(runtime, pluginHost);

        // 卸载插件上下文前先停掉搜词广播，正在跑的搜索任务会钉住插件程序集。
        pluginHost.OnBeforeUnload += () => _lyricsBoard.StopBroadcast();

        Dashboard = new DashboardViewModel(runtime);
        NowPlaying = new NowPlayingViewModel(runtime, Progress, pluginHost, _lyricsBoard);
        Library = new LibraryViewModel(runtime, pluginHost);
        PluginCenter = new PluginCenterViewModel(runtime, pluginHost, Downloads);
        Settings = new SettingsViewModel(runtime, pluginHost);

        NavEntries =
        [
            new NavEntry("home", "首页", "\uE80F", Dashboard),
            new NavEntry("nowplaying", "正在播放", "\uE768", NowPlaying),
            new NavEntry("library", "场景库", "\uE91B", Library),
            new NavEntry("plugins", "插件中心", "\uE71D", PluginCenter),
            new NavEntry("settings", "设置", "\uE713", Settings)
        ];

        _selectedNav = NavEntries[0];
        _currentPage = Dashboard;

        Dashboard.SceneManagerRequested += (_, _) =>
        {
            SelectedNav = Nav("library");
            Library.SwitchToScenesCommand.Execute(null);
        };
        Dashboard.LibraryRequested += (_, _) =>
        {
            SelectedNav = Nav("library");
            Library.SwitchToWorkCommand.Execute(null);
        };

        NowPlaying.LibraryRequested += (_, workId) =>
        {
            SelectedNav = Nav("library");
            Library.FocusWork(workId, openScenes: true);
        };
        NowPlaying.OpenLyricsSettingsRequested += (_, pluginId) =>
        {
            Settings.FocusPlugin(pluginId);
            SelectedNav = Nav("settings");
        };
        NowPlaying.InstallOnlineLyricsRequested += (_, _) =>
        {
            PluginCenter.HighlightPlugin("lyrics", "请安装「在线歌词」插件以开启自动匹配歌词");
            SelectedNav = Nav("plugins");
        };

        PluginCenter.OpenPluginSettingsRequested += (_, pluginId) =>
        {
            Settings.FocusPlugin(pluginId);
            SelectedNav = Nav("settings");
        };

        Settings.OpenPluginCenterRequested += (_, _) => SelectedNav = Nav("plugins");
        Settings.OpenThemeStoreRequested += (_, _) =>
        {
            PluginCenter.KindFilter = "样式包";
            SelectedNav = Nav("plugins");
        };

        runtime.StateChanged += OnStateChanged;
        App.ThemeChanged += RefreshNavIcons;
        RefreshNavIcons();
        ApplyState(runtime.State);
        _toastBootstrapped = true;

        // 播放器不会每秒发事件，进度得自己按节拍算。半秒一次对进度条足够，也不折腾 UI 线程。
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _progressTimer.Start();
        UpdateProgress();
    }

    /// <summary>窗口要关了就把订阅全断掉，别再往已经关掉的窗口上推状态。</summary>
    public void Detach()
    {
        _runtime.StateChanged -= OnStateChanged;
        App.ThemeChanged -= RefreshNavIcons;
        _progressTimer.Stop();

        _wallpaperConsole?.Close();
        _wallpaperConsole = null;

        _desktopLyrics?.Close();
        _desktopLyrics = null;

        foreach (var toast in _trackToasts.Values) toast.Close();
        _trackToasts.Clear();
    }

    /// <summary>同步样式包里的左侧导航自定义图标，未提供则回退默认字体图标。</summary>
    private void RefreshNavIcons()
    {
        var icons = App.CurrentThemeIcons;
        foreach (var entry in NavEntries)
        {
            if (icons.TryGetValue(entry.Key, out var path) && File.Exists(path))
                entry.CustomIcon = LoadNavIcon(path);
            else
                entry.CustomIcon = null;
        }
    }

    private static ImageSource? LoadNavIcon(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = 32;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"导航图标加载失败：{path}", exception);
            return null;
        }
    }

    /// <summary>播放进度，底部条和正在播放页共用这一份。</summary>
    public PlaybackProgress Progress { get; } = new();

    /// <summary>插件安装/更新的下载队列，右下角浮窗显示。切到别的页面也看得见。</summary>
    public DownloadCenter Downloads { get; } = new();

    public IReadOnlyList<NavEntry> NavEntries { get; }

    public DashboardViewModel Dashboard { get; }
    public NowPlayingViewModel NowPlaying { get; }
    public LibraryViewModel Library { get; }
    public PluginCenterViewModel PluginCenter { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private NavEntry _selectedNav;
    [ObservableProperty] private ObservableObject _currentPage;
    [ObservableProperty] private string _pageTitle = "首页";
    [ObservableProperty] private string _pageSubtitle = "";
    [ObservableProperty] private bool _showPageHeader = true;

    /// <summary>处于正在播放页且当前有封面时，主窗口整窗铺开封面高斯模糊并玻璃化侧边栏与底栏。</summary>
    public bool ShowCoverBackdrop => !ShowPageHeader && HasCover;

    partial void OnShowPageHeaderChanged(bool value) => OnPropertyChanged(nameof(ShowCoverBackdrop));
    partial void OnHasCoverChanged(bool value) => OnPropertyChanged(nameof(ShowCoverBackdrop));

    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private bool _hasCover;
    [ObservableProperty] private string _nowTitle = "没有正在播放的媒体";
    [ObservableProperty] private string _nowSubtitle = "等待播放器";
    [ObservableProperty] private string _playbackText = "无媒体";
    [ObservableProperty] private Brush _playbackBrush = PausedBrush;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _backendText = "";

    partial void OnSelectedNavChanged(NavEntry value)
    {
        CurrentPage = value.Page;
        // 正在播放页走全出血沉浸布局，不顶一块固定页头，让封面高斯模糊一路铺到顶边。
        ShowPageHeader = value.Page is not NowPlayingViewModel;
        NowPlaying.SetActive(value.Page is NowPlayingViewModel);
        PageTitle = value.Label;
        PageSubtitle = value.Page switch
        {
            DashboardViewModel => "正在播放的音乐，正在改变的空间",
            NowPlayingViewModel => "当前曲目的完整信息",
            LibraryViewModel => "作品、歌曲与桌面场景",
            PluginCenterViewModel => "从插件仓库读取的扩展",
            SettingsViewModel => "",
            _ => string.Empty
        };

        if (value.Page is IRefreshable refreshable) refreshable.Refresh();
    }

    private void OnStateChanged(object? sender, RadioState state) =>
        Application.Current.Dispatcher.InvokeAsync(() => ApplyState(state));

    private void ApplyState(RadioState state)
    {
        Dashboard.ApplyState(state);
        NowPlaying.ApplyState(state);

        var playback = state.Playback;
        NowTitle = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "没有正在播放的媒体";

        NowSubtitle = playback.HasSession
            ? string.Join(" · ", new[] { playback.Artist, state.Match.Work?.Name, playback.SourceName }
                .Where(part => !string.IsNullOrWhiteSpace(part)))
            : "等待播放器";

        var playing = state.Playback.HasSession && playback.IsPlaying;
        IsPlaying = playing;
        PlaybackText = !state.Playback.HasSession ? "无媒体" : playback.IsPlaying ? "播放中" : "已暂停";
        PlaybackBrush = playing ? PlayingBrush : PausedBrush;

        // 任务栏预览那张图只放封面，换了才重画。
        if (!ReferenceEquals(_lastArtworkBytes, playback.Artwork))
        {
            _lastArtworkBytes = playback.Artwork;
            Cover = ArtworkImage.Create(playback.Artwork);
            HasCover = Cover is not null;
            TaskbarThumbnail.SetCover(playback.Artwork);
        }

        // 开启「强调色跟随音乐封面主色」时，随曲目封面实时更新全局强调色并广播给桌面挂件。
        var coverAccentHex = _runtime.Settings.FollowCoverAccent && playback.HasSession
            ? CoverAccentExtractor.ExtractHex(playback.Artwork)
            : null;
        App.SetCoverAccentOverride(coverAccentHex);

        BackendText = _runtime.Wallpaper.IsAvailable
            ? _runtime.Wallpaper.ProviderName
            : "壁纸后端未就绪";

        UpdateWallpaperConsole(state);
        UpdateTrackToast(state);
    }

    private void UpdateTrackToast(RadioState state)
    {
        var playback = state.Playback;
        if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title)) return;

        var key = $"{playback.Title}\u001F{playback.Artist}";
        if (!_toastBootstrapped)
        {
            // 仅静默跳过启动那一刻已经在播的歌；启动后任何播放器新开播或切歌都会弹出通知
            _lastToastTrackKey = key;
            return;
        }

        var badgeText = !string.IsNullOrWhiteSpace(state.CurrentScene?.Name)
            ? state.CurrentScene.Name
            : state.Match.Work?.Name;
        var avoidTopConsole = _wallpaperConsole is { IsVisible: true } && DesktopLyricsEnabled();

        if (string.Equals(key, _lastToastTrackKey, StringComparison.Ordinal))
        {
            // 同一首歌的封面或场景名往往晚一拍到达，胶囊还在展示时原地无缝补上
            foreach (var toast in _trackToasts.Values)
            {
                if (!toast.IsVisible) continue;
                toast.UpdateMetadata(
                    playback.Title,
                    playback.Artist,
                    badgeText,
                    playback.Artwork,
                    ResolveToastAccent(playback.Artwork),
                    avoidTopConsole,
                    playback.IsPlaying);
            }
            return;
        }

        _lastToastTrackKey = key;

        var settings = _runtime.Settings;
        if (!settings.TrackToastEnabled) return;
        if (!settings.TrackToastShowInFullscreen && DimensionalRadio.Core.Wallpaper.FullscreenDetector.IsForegroundFullscreen())
        {
            RadioLog.Info($"[切歌通知] 跳过（前台全屏避让）：{playback.Title}");
            return;
        }

        RadioLog.Info($"[切歌通知] 弹出：{playback.Title} · {playback.Artist}（停留 {settings.TrackToastDurationSeconds:0}s）");
        ShowTrackToasts(playback.Title, playback.Artist, badgeText, playback.Artwork, playback.IsPlaying, settings);
    }

    /// <summary>在设置「通知」页点击预览时，按当前最新设置立刻在目标显示器弹出切歌通知。</summary>
    public void PreviewTrackToast()
    {
        var settings = _runtime.Settings;
        var state = _runtime.State;
        var playback = state.Playback;
        var hasTrack = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title);
        var title = hasTrack ? playback.Title : "次元电台 · 通知效果预览";
        var artist = hasTrack ? playback.Artist : "Dimensional Radio";
        var badge = hasTrack ? (state.CurrentScene?.Name ?? state.Match.Work?.Name) : "示例预览";
        var artwork = hasTrack ? playback.Artwork : null;

        ShowTrackToasts(title, artist, badge, artwork, !hasTrack || playback.IsPlaying, settings);
    }

    private void ShowTrackToasts(
        string title,
        string artist,
        string? badgeText,
        byte[]? artwork,
        bool isPlaying,
        RadioSettings settings)
    {
        var accent = ResolveToastAccent(artwork);
        var availableCount = DimensionalRadio.Core.Wallpaper.Monitors.All().Count;
        var targetMonitors = settings.TrackToastMonitors
            .Where(i => i >= 0 && i < availableCount)
            .Distinct()
            .ToList();
        if (targetMonitors.Count == 0) targetMonitors.Add(0);

        var desktopLyricsOn = DesktopLyricsEnabled();
        var avoidTopConsole = _wallpaperConsole is { IsVisible: true } && desktopLyricsOn;
        var avoidBottomConsole = _wallpaperConsole is { IsVisible: true } && !desktopLyricsOn;

        foreach (var monitorIndex in targetMonitors)
        {
            if (!_trackToasts.TryGetValue(monitorIndex, out var toast))
            {
                toast = new TrackToastWindow(
                    onOpenNowPlaying: () =>
                    {
                        SelectedNav = Nav("nowplaying");
                        if (Application.Current.MainWindow is { } win)
                        {
                            if (!win.IsVisible) win.Show();
                            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
                            win.Activate();
                        }
                    },
                    readSpectrum: _plugins.ReadAudioSpectrum,
                    onPrevious: () => _ = _runtime.TryPreviousAsync(),
                    onPlayPause: () => _ = _runtime.TryPlayPauseAsync(),
                    onNext: () => _ = _runtime.TryNextAsync());
                _trackToasts[monitorIndex] = toast;
            }

            // 主屏开着桌面歌词时，底部居中通知自动走顶部居中，避免与桌面歌词重叠同时仍贴屏幕边缘。
            var effectivePosition = monitorIndex == 0 && desktopLyricsOn && settings.TrackToastPosition == TrackToastPosition.BottomCenter
                ? TrackToastPosition.TopCenter
                : settings.TrackToastPosition;

            toast.ShowTrack(
                title,
                artist,
                badgeText,
                artwork,
                accent,
                settings.TrackToastDurationSeconds,
                avoidTopConsole,
                isPlaying,
                effectivePosition,
                settings.TrackToastHoverMode,
                monitorIndex,
                avoidBottomConsole);
        }
    }

    private static Color ResolveToastAccent(byte[]? artwork)
    {
        var accent = Application.Current?.TryFindResource("AccentBrush") is SolidColorBrush themeBrush
            ? themeBrush.Color
            : Color.FromRgb(0x7D, 0xD3, 0xFC);
        var coverHex = CoverAccentExtractor.ExtractHex(artwork);
        try
        {
            if (!string.IsNullOrWhiteSpace(coverHex) && ColorConverter.ConvertFromString(coverHex) is Color parsed)
                accent = parsed;
        }
        catch
        {
        }
        return accent;
    }

    /// <summary>建一支冻结的画刷，赋值给属性后不会被 WPF 再改，复用也不怕。</summary>
    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>桌面有壁纸的时候才冒那个三个点的小悬浮窗。</summary>
    private void UpdateWallpaperConsole(RadioState state)
    {
        var shouldShow = state.CurrentScene is not null && state.WallpaperError is null;

        if (shouldShow)
        {
            _wallpaperConsole ??= new WallpaperConsoleWindow(_runtime);

            // 桌面歌词开着的话，胶囊要在创建时就知道自己该待在顶部。
            _wallpaperConsole.DockAboveLyrics(DesktopLyricsEnabled());

            if (!_wallpaperConsole.IsVisible) _wallpaperConsole.Show();

            // 换了新场景就亮一下，平时它自己会淡下去。
            var sceneId = state.CurrentScene!.Id;
            if (sceneId != _consoleSceneId)
            {
                _consoleSceneId = sceneId;
                _wallpaperConsole.Pulse();
            }

            return;
        }

        _consoleSceneId = 0;

        if (_wallpaperConsole is { IsVisible: true }) _wallpaperConsole.Hide();
    }

    private void UpdateProgress()
    {
        Progress.Update(_runtime.State.Playback, DateTimeOffset.Now);
        UpdateDesktopLyrics();
    }

    /// <summary>
    /// 桌面歌词是歌词插件带的能力，开关也在插件自己声明的设置里；没装插件或没勾就不出来。
    /// 每半秒对一次设置，用户在设置页改完不用重启。
    /// </summary>
    private void UpdateDesktopLyrics()
    {
        var enabled = DesktopLyricsEnabled();

        // 歌词开着，三点胶囊让到顶部；关掉再回底部。
        _wallpaperConsole?.DockAboveLyrics(enabled);

        if (!enabled)
        {
            if (_desktopLyrics is { IsVisible: true }) _desktopLyrics.Hide();
            return;
        }

        // 调试开关是歌词插件自己声明的设置项（开发者选项抽屉里），窗只管按值开日志。
        var autoInverse = DesktopAutoInverse();
        _desktopLyrics ??= new DesktopLyricsWindow(_lyricsBoard, () =>
        {
            var id = DesktopLyricsSettingsPluginId();
            return id is not null && _plugins.GetSetting(id, "debug") == "1";
        }, autoInverse);
        _desktopLyrics.SetAutoInverse(autoInverse);
        if (!_desktopLyrics.IsVisible) _desktopLyrics.Show();
    }

    /// <summary>桌面歌词设置挂在在线歌词插件（lyrics）名下；装了本地歌词等多个 ILyricsPlugin 时优先认它，不按加载顺序盲取第一个。</summary>
    private string? DesktopLyricsSettingsPluginId()
    {
        var list = _plugins.LyricsPlugins;
        if (list.Count == 0) return null;

        var primary = list.FirstOrDefault(p => string.Equals(p.Id, "lyrics", StringComparison.Ordinal));
        return (primary ?? list[0]).Id;
    }

    /// <summary>装没装歌词插件、用户勾没勾桌面显示。</summary>
    private bool DesktopLyricsEnabled()
    {
        var id = DesktopLyricsSettingsPluginId();
        return id is not null && _plugins.GetSetting(id, "desktop") == "1";
    }

    /// <summary>桌面歌词跟不跟背景换字色；设置项默认开着，只有明确关掉才停。</summary>
    private bool DesktopAutoInverse()
    {
        var id = DesktopLyricsSettingsPluginId();
        if (id is null) return false;

        var value = _plugins.GetSetting(id, "desktop.autoInverse");
        return value is not ("0" or "false" or "False");
    }

    private NavEntry Nav(string key) => NavEntries.First(entry => entry.Key == key);
}
