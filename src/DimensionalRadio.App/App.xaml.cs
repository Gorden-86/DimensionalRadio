using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DimensionalRadio.App.Themes;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using System.Windows.Media;
using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Themes;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Telemetry;
using Microsoft.Win32;

namespace DimensionalRadio.App;

public partial class App : Application
{
    private RadioRuntime? _runtime;
    private SettingsStore? _settings;
    private TrayIcon? _tray;
    private GlobalHotkeyManager? _hotkeys;
    private static ResourceDictionary? _paletteSlot;

    /// <summary>占用住这个命名互斥体，一个用户会话里就只能有一份在跑。</summary>
    private static Mutex? _instanceLock;

    /// <summary>第二次启动时广播给已经开着的那个，让它的窗口亮出来。</summary>
    private static readonly int ActivateMessage = RegisterWindowMessage("DimensionalRadio.Activate");

    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    /// <summary>托盘图标。主窗口收起来之后还能从这里叫回来。</summary>
    internal static TrayIcon? Tray { get; private set; }

    /// <summary>插件宿主。托盘菜单的挂件管理从这里走，没建好之前是 null。</summary>
    internal static PluginHost? Host { get; private set; }

    /// <summary>核心运行时，供托盘菜单、全局热键与主窗口快捷操作复用。</summary>
    internal static RadioRuntime? Runtime { get; private set; }

    /// <summary>全局快捷键管理器，设置页改键后实时调用 Apply 刷新。</summary>
    internal static GlobalHotkeyManager? Hotkeys { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 一个用户只开一个：再点一次就把已经开着的叫到前台，自己退掉。
        var launchPackPath = ExtractPackArgument(e.Args);
        _instanceLock = new Mutex(initiallyOwned: true, @"Local\DimensionalRadio.SingleInstance", out var isFirst);

        if (!isFirst)
        {
            if (!string.IsNullOrWhiteSpace(launchPackPath))
                WritePendingPackHandoff(launchPackPath);
            PostMessage(HwndBroadcast, ActivateMessage, IntPtr.Zero, IntPtr.Zero);
            Shutdown();
            return;
        }

        // 为当前用户注册 .drpack 原生文件关联（绿色版 / 安装版均生效），双击直接用次元电台打开。
        EnsureDrPackFileAssociation();

        // 所有窗口——包括插件自己弹的——统一圆角和标题栏配色，别每个窗口抄一遍。
        WindowAppearance.RegisterForAllWindows();

        DispatcherUnhandledException += OnUnhandledException;

        try
        {
            var appVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

            // 检测到 1.0.0 以前留下的旧数据时，在任何数据库/插件加载前整目录清空并自动重启。
            if (DataVersionGuard.ResetIfLegacy(AppPaths.Root, appVersion))
            {
                RestartCurrentProcess();
                return;
            }

            AppPaths.EnsureCreated();
            SongTitleNormalizer.WarmUp();

            var settings = new SettingsStore();
            settings.Load();
            _settings = settings;
            ApplyColorScheme(settings.Current.ColorScheme);

            // 首次启动（或通过环境变量 DIMRADIO_SHOW_ONBOARDING=1 预览）先走三页引导流程。
            var forceOnboarding = string.Equals(
                Environment.GetEnvironmentVariable("DIMRADIO_SHOW_ONBOARDING"), "1", StringComparison.Ordinal);
            if (!settings.Current.OnboardingCompleted || forceOnboarding)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var onboarding = new Views.OnboardingWindow(settings.Current, settings.Save);
                var accepted = onboarding.ShowDialog() == true;
                if (!accepted)
                {
                    Shutdown();
                    return;
                }
            }

            var library = new LibraryStore();
            _runtime = new RadioRuntime(library, settings);
            Runtime = _runtime;

            // 先开始监听再建界面：界面初始化时读到的监听状态才是准的。
            if (settings.Current.MonitorOnStartup) _runtime.StartMonitoring();

            // 下载目录里三天没播放也没绑成壁纸的视频，启动时在后台清一次，别耽误开窗。
            if (settings.Current.CleanUnusedVideos)
            {
                var current = settings.Current;
                _ = Task.Run(() => DownloadSweeper.Clean(
                    current.VideoDirectory, library.BoundResourcePaths(), library.ReadResourceUsage(),
                    TimeSpan.FromDays(3)));
            }

            // 插件统一安装在用户数据目录（%LocalAppData%\DimensionalRadio\plugins），不随主程序打包内置。
            var pluginDirectory = AppPaths.PluginDirectory;
            ProcessPendingDeletes();
            _ = Task.Run(CleanupUpdatePackages);

            var trusted = await ResolveTrustedPluginsAsync(settings);
            var loadResult = PluginLoader.LoadAll(pluginDirectory, trusted,
                skipVerification: settings.Current.AllowUnverifiedPlugins);

            RadioLog.Info($"插件目录 {pluginDirectory}：登记 {trusted.Count} 个，加载 {loadResult.Loaded.Count} 个，拒绝 {loadResult.Rejected.Count} 个");

            var host = new PluginHost(_runtime, pluginDirectory, trusted, loadResult);
            Host = host;

            var window = new MainWindow { DataContext = new MainViewModel(_runtime, host) };
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();

            // 匿名启动统计（用户同意引导且开关开启时才异步上报，零启动阻塞）。
            var screen = $"{(int)SystemParameters.PrimaryScreenWidth}x{(int)SystemParameters.PrimaryScreenHeight}";
            UmamiTelemetry.TrackAppStarted(settings, appVersion, screen);

            // 启动 3 秒后静默检查一次新版本（走全局「仓库线路」加速），仅发现未忽略的新版本时弹出更新亮点。
            _ = CheckUpdateOnStartupAsync(appVersion, settings);
            // 启动静默同步 GitHub 赞助者致谢名单到本地副本，离线时自动沿用上次缓存。
            _ = SponsorsStore.SyncFromGitHubAsync(settings.Current.PluginMirror);

            // 桌面面板插件（频谱这类）按设置上桌。窗口出来后再喊，面板才能拿对工作区尺寸。
            foreach (var panel in host.DesktopPanels)
            {
                try
                {
                    panel.RefreshPanel();
                }
                catch (Exception exception)
                {
                    RadioLog.Warn($"桌面面板 {panel.Name} 启动失败", exception);
                }
            }

            // 任务栏封面按设置开机就生效，不用等用户点进设置页才应用。
            TaskbarThumbnail.SetEnabled(settings.Current.TaskbarCover);

            // 第二次启动发的激活消息从窗口消息接，走 WPF 自己的 Show，别用 Win32 硬拉 —— 状态会错。
            (PresentationSource.FromVisual(window) as HwndSource)?.AddHook(OnActivateMessage);

            _tray = new TrayIcon();
            Tray = _tray;

            _hotkeys = new GlobalHotkeyManager(OnHotkeyTriggered);
            Hotkeys = _hotkeys;
            _hotkeys.Apply(settings.Current.HotkeysEnabled, settings.Current.Hotkeys);

            if (!string.IsNullOrWhiteSpace(launchPackPath))
            {
                var pathToOpen = launchPackPath;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
                {
                    if (MainWindow?.DataContext is MainViewModel vm)
                        await vm.Library.ImportDroppedPackFileAsync(pathToOpen);
                });
            }
        }
        catch (Exception exception)
        {
            RadioLog.Error("启动失败", exception);
            MessageBox.Show($"启动失败：{exception.Message}\n\n日志：{AppPaths.LogDirectory}",
                "次元电台", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task CheckUpdateOnStartupAsync(string currentVersion, SettingsStore settings)
    {
        try
        {
            await Task.Delay(3000);
            var result = await AppUpdateChecker.CheckAsync(currentVersion, settings.Current.PluginMirror);
            if (result.Status != AppUpdateStatus.UpdateAvailable) return;
            if (!string.IsNullOrWhiteSpace(result.LatestVersion) &&
                string.Equals(settings.Current.IgnoredUpdateVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (MainWindow is not { IsLoaded: true } owner) return;
                var markdown = $"# {result.Title}\n\n当前版本：`v{currentVersion}` → 最新版本：`v{result.LatestVersion}`\n\n{result.ReleaseNotes}";
                var choice = Views.TextContentWindow.ShowUpdatePrompt(owner, $"发现新版本 v{result.LatestVersion}", markdown);
                if (choice == Views.UpdatePromptChoice.Download)
                {
                    _ = DownloadAppUpdateAsync(result, settings.Current.PluginMirror);
                }
                else if (choice == Views.UpdatePromptChoice.IgnoreVersion && !string.IsNullOrWhiteSpace(result.LatestVersion))
                {
                    var updated = settings.Current.Clone();
                    updated.IgnoredUpdateVersion = result.LatestVersion;
                    _runtime?.UpdateSettings(updated);
                    if (owner is MainWindow main) main.ShowToast($"已忽略 v{result.LatestVersion} 更新提示");
                }
            });
        }
        catch (Exception exception)
        {
            RadioLog.Warn("启动自动检查更新异常", exception);
        }
    }

    /// <summary>
    /// 主程序更新内置下载入口：有 Release 二进制资产时走「仓库线路」+ 右下角 DownloadCenter 进度条，
    /// 下完自动在资源管理器定位安装包；无直接资产时回退打开 Release 页面。
    /// </summary>
    public static async Task DownloadAppUpdateAsync(AppUpdateResult result, PluginMirror mirror)
    {
        if (!result.HasDirectAsset)
        {
            if (!string.IsNullOrWhiteSpace(result.DownloadUrl)) Shell.OpenUrl(result.DownloadUrl);
            return;
        }

        var main = Current?.MainWindow as MainWindow;
        var downloads = (main?.DataContext as MainViewModel)?.Downloads;
        var task = downloads?.Begin($"次元电台 v{result.LatestVersion}");
        if (task is not null) task.Status = "正在下载安装包…";

        try
        {
            var progress = new Progress<double>(p =>
            {
                if (task is null) return;
                task.Progress = p;
                task.Status = "正在下载安装包…";
            });

            var savedPath = await AppUpdateChecker.DownloadUpdateAsync(
                result.AssetDownloadUrl!,
                result.AssetName!,
                mirror,
                progress,
                result.ExpectedSha256,
                result.ChecksumFileUrl);

            if (savedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (task is not null) downloads?.Finish(task, "正在启动安装程序…");
                main?.ShowToast($"v{result.LatestVersion} 校验通过，正在启动安装程序…");

                Process.Start(new ProcessStartInfo
                {
                    FileName = savedPath,
                    UseShellExecute = true
                });

                // 启动安装程序后自动退出当前主程序，避免覆盖安装时文件被占用；安装完成后由安装器自动重启新版。
                Current?.Shutdown();
            }
            else
            {
                if (task is not null) downloads?.Finish(task, "下载完成");
                main?.ShowToast($"v{result.LatestVersion} 已下载完成，已打开所在目录");

                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{savedPath}\"",
                    UseShellExecute = true
                });
            }
        }
        catch (InvalidDataException exception)
        {
            RadioLog.Warn("内置下载主程序校验失败", exception);
            if (task is not null) downloads?.Finish(task, "校验失败", failed: true);
            main?.ShowToast(exception.Message);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("内置下载主程序更新失败", exception);
            if (task is not null) downloads?.Finish(task, "下载失败", failed: true);
            main?.ShowToast("内置下载失败，请尝试切换仓库线路或前往发布页下载");
        }
    }

    private static string _activeScheme = "Dark";
    private static string? _coverAccentHex;

    /// <summary>当前生效的封面主色覆盖值；未开启或未播放带封面曲目时为 null。</summary>
    public static string? ActiveCoverAccentHex => _coverAccentHex;

    /// <summary>
    /// 动态覆盖当前主题的强调色（来自歌曲封面主色）；传 null 恢复当前配色方案原本的强调色。
    /// </summary>
    public static void SetCoverAccentOverride(string? hex)
    {
        var normalized = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim();
        if (string.Equals(_coverAccentHex, normalized, StringComparison.OrdinalIgnoreCase)) return;

        _coverAccentHex = normalized;
        ApplyColorScheme(_activeScheme);
    }

    /// <summary>
    /// 按设置里的名字应用配色：内置方案走 <see cref="ApplyPalette"/>，
    /// 装了样式包就走 <see cref="ApplyTheme"/>。名字对不上就退回默认。
    /// </summary>
    public static void ApplyColorScheme(string scheme)
    {
        _activeScheme = string.IsNullOrWhiteSpace(scheme) ? "Dark" : scheme;
        const string themePrefix = "theme:";

        if (scheme.StartsWith(themePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = scheme[themePrefix.Length..];
            var package = new ThemePackageStore().LoadAll().FirstOrDefault(item => item.Id == id);

            if (package is not null)
            {
                ApplyTheme(package);
                return;
            }

            RadioLog.Warn($"样式包「{id}」不存在，改用默认配色");
            ApplyPalette("Dark");
            return;
        }

        ApplyPalette(scheme);
    }

    /// <summary>应用一个样式包：配色覆盖到当前方案上，再挂背景图。</summary>
    public static void ApplyTheme(ThemePackage package)
    {
        try
        {
            // 样式包只声明它想改的那几个键，剩下的沿用暗色那套。
            var palette = PaletteCatalog.Build("Dark");

            foreach (var (key, value) in package.Colors)
            {
                if (!ThemePackage.ColorKeys.Contains(key, StringComparer.Ordinal)) continue;

                if (ColorConverter.ConvertFromString(value) is Color color)
                    palette[key] = new SolidColorBrush(color);
            }

            ApplyCoverAccentIfEnabled(palette);
            SetPalette(palette);

            IsLightTheme = palette["BgBrush"] is SolidColorBrush background &&
                           background.Color.R + background.Color.G + background.Color.B > 380;

            UpdateThemeSnapshot(palette, package.Icons);

            if (Current.MainWindow is MainWindow window)
            {
                window.ApplyTitleBarTheme(!IsLightTheme);
                window.ApplyBackdrop(package.BackgroundPath);
            }

            ThemeChanged?.Invoke();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"样式包「{package.Name}」应用失败", exception);
        }
    }

    /// <summary>更新完成重启后，自动清理 updates 目录里残留的安装包与未完成临时文件。</summary>
    private static void CleanupUpdatePackages()
    {
        var dir = Path.Combine(AppPaths.Root, "updates");
        if (!Directory.Exists(dir)) return;

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                File.Delete(file);
                removed++;
            }
            catch
            {
                // 若文件正被外部程序占用则先跳过，下次启动再清。
            }
        }

        if (removed > 0) RadioLog.Info($"已清理 {removed} 个残留更新包文件");
    }

    /// <summary>上次卸载时删不掉的文件，趁现在插件还没加载，补删掉。</summary>
    private static void ProcessPendingDeletes()
    {
        var path = AppPaths.PendingDeletePath;
        if (!File.Exists(path)) return;

        var remaining = new List<string>();

        foreach (var file in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(file)) continue;

            try
            {
                if (File.Exists(file)) File.Delete(file);
                RadioLog.Info($"补删待删文件：{file}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                remaining.Add(file);
            }
        }

        if (remaining.Count > 0) File.WriteAllLines(path, remaining);
        else File.Delete(path);
    }

    /// <summary>
    /// 拿「文件名 → MD5」这张信任表：优先用上次拉到的缓存，没有缓存就现拉一次。
    /// 拉不到就不加载任何插件 —— 宁可少一个功能，也不要执行来路不明的代码。
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, string>> ResolveTrustedPluginsAsync(SettingsStore settings)
    {
        var cached = PluginIndexCache.Load();
        if (cached.Count > 0) return cached;

        try
        {
            var entries = await new PluginCatalog(settings.Current.PluginMirror).FetchAsync();

            // 首次运行没有缓存，就拿清单当初始信任表；之后就只看本地装了什么。
            PluginIndexCache.Merge(PluginIndexCache.FromEntries(entries));
            return PluginIndexCache.Load();
        }
        catch (PluginFeedException exception)
        {
            RadioLog.Warn($"拉不到插件清单，这次不加载任何插件：{exception.Message}");
            return cached;
        }
    }

    /// <summary>
    /// 换配色：只替换合并字典里的第 0 项，控件模板一个都不用动。
    /// 设置里写了不认识的方案名就退回默认，不让一个坏字符串把界面弄成黑白。
    /// </summary>
    /// <summary>当前是不是浅色主题，窗口初始化标题栏时要看它。</summary>
    public static bool IsLightTheme { get; private set; }

    /// <summary>当前生效主题的色盘快照，供桌面组件插件同步明暗与配色。</summary>
    public static DimensionalRadio.Plugins.ThemePalette? CurrentThemePalette { get; private set; }

    /// <summary>当前样式包声明的左侧导航自定义图标（键为 NavEntry.Key，值为本地图片路径）。</summary>
    public static IReadOnlyDictionary<string, string> CurrentThemeIcons { get; private set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>切换内置配色或样式包后广播，用于刷新左侧自定义图标与全部桌面组件。</summary>
    public static event Action? ThemeChanged;

    public static void ApplyPalette(string scheme)
    {
        try
        {
            var palette = PaletteCatalog.Build(scheme);

            // 浅色还是深色看背景亮度，不认名字 —— 以后 JSON 里多一套浅色也能自己判断。
            IsLightTheme = palette["BgBrush"] is SolidColorBrush background &&
                           background.Color.R + background.Color.G + background.Color.B > 380;

            ApplyCoverAccentIfEnabled(palette);
            SetPalette(palette);
            UpdateThemeSnapshot(palette, null);

            // 窗口已经起来了就顺手把标题栏和背景也刷一遍。
            if (Current.MainWindow is MainWindow window)
            {
                window.ApplyTitleBarTheme(!IsLightTheme);
                window.ApplyBackdrop(null);
            }

            ThemeChanged?.Invoke();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"配色「{scheme}」加载失败，保持当前配色", exception);

            // 启动时一套都没加载成功，界面会没有颜色可用，先拿默认那套顶住。
            if (_paletteSlot is null)
            {
                var fallback = PaletteCatalog.Build(PaletteCatalog.All[0]);
                SetPalette(fallback);
                UpdateThemeSnapshot(fallback, null);
            }
        }
    }

    private static void ApplyCoverAccentIfEnabled(ResourceDictionary palette)
    {
        if (string.IsNullOrWhiteSpace(_coverAccentHex)) return;
        if (ColorConverter.ConvertFromString(_coverAccentHex) is not Color accent) return;

        palette["AccentBrush"] = new SolidColorBrush(accent);
        palette["AccentSoftBrush"] = new SolidColorBrush(Color.FromArgb(0x2A, accent.R, accent.G, accent.B));

        // 按封面强调色感知亮度自动挑深字或白字，确保主按钮和选中胶囊文字始终清晰可读。
        var luminance = 0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B;
        palette["OnAccentBrush"] = new SolidColorBrush(
            luminance > 158 ? Color.FromRgb(0x10, 0x11, 0x16) : Colors.White);
    }

    private static void UpdateThemeSnapshot(ResourceDictionary palette, IReadOnlyDictionary<string, string>? icons)
    {
        static string HexOf(ResourceDictionary dict, string key, string fallback)
        {
            if (dict[key] is SolidColorBrush brush)
                return $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
            return fallback;
        }

        CurrentThemePalette = new DimensionalRadio.Plugins.ThemePalette(
            IsLightTheme,
            HexOf(palette, "BgBrush", "#101116"),
            HexOf(palette, "PanelBrush", "#191B23"),
            HexOf(palette, "PanelAltBrush", "#222530"),
            HexOf(palette, "TextBrush", "#F1F1F5"),
            HexOf(palette, "MutedBrush", "#9295A3"),
            HexOf(palette, "AccentBrush", "#8B9CF6"),
            HexOf(palette, "BorderBrush", "#2D303C"));

        CurrentThemeIcons = icons ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 配色字典固定插在第 0 位：Theme.xaml 里的 DynamicResource 都在它后面，
    /// 换主题时只替换这一项，控件模板一个都不用重载。
    /// </summary>
    private static void SetPalette(ResourceDictionary palette)
    {
        var dictionaries = Current.Resources.MergedDictionaries;

        if (_paletteSlot is not null && dictionaries.Contains(_paletteSlot))
            dictionaries[dictionaries.IndexOf(_paletteSlot)] = palette;
        else
            dictionaries.Insert(0, palette);

        _paletteSlot = palette;
    }

    /// <summary>收到"再来一份"的广播，把主窗口从托盘或者最小化里叫出来。</summary>
    private IntPtr OnActivateMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != ActivateMessage) return IntPtr.Zero;

        handled = true;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (MainWindow is not { } window) return;

            window.Show();

            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;

            window.Activate();

            // 前台窗口有系统限制，借一下 Topmost 再放下，基本都能到最前面。
            window.Topmost = true;
            window.Topmost = false;

            // 若是用户双击 .drpack 唤起的，把待打开路径接过来弹出预览确认窗。
            var pendingPack = ConsumePendingPackHandoff();
            if (!string.IsNullOrWhiteSpace(pendingPack) && window.DataContext is MainViewModel vm)
                _ = vm.Library.ImportDroppedPackFileAsync(pendingPack);
        }));

        return IntPtr.Zero;
    }

    private static string PendingPackHandoffPath => Path.Combine(AppPaths.Root, "pending-open-pack.txt");

    private static string? ExtractPackArgument(string[] args)
    {
        foreach (var arg in args)
        {
            var trimmed = arg.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            if ((trimmed.EndsWith(WorkPackService.FullExtension, StringComparison.OrdinalIgnoreCase) ||
                 trimmed.EndsWith(WorkPackService.LightExtension, StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(trimmed))
            {
                return trimmed;
            }
        }
        return null;
    }

    private static void WritePendingPackHandoff(string filePath)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(PendingPackHandoffPath, filePath);
        }
        catch
        {
        }
    }

    private static string? ConsumePendingPackHandoff()
    {
        try
        {
            if (!File.Exists(PendingPackHandoffPath)) return null;
            var path = File.ReadAllText(PendingPackHandoffPath).Trim();
            File.Delete(PendingPackHandoffPath);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>在 HKCU\Software\Classes 注册 .drpack 关联与图标，无需管理员权限。</summary>
    private static void EnsureDrPackFileAssociation()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            const string progId = "DimensionalRadio.WorkPack";
            var desiredCommand = $"\"{exePath}\" \"%1\"";

            using var existingCmd = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{progId}\shell\open\command");
            var currentCommand = existingCmd?.GetValue(null) as string;
            if (string.Equals(currentCommand, desiredCommand, StringComparison.OrdinalIgnoreCase))
                return;

            using (var extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{WorkPackService.FullExtension}"))
            {
                extKey.SetValue(null, progId);
            }
            using (var progKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
            {
                progKey.SetValue(null, "次元电台作品包");
                using var iconKey = progKey.CreateSubKey("DefaultIcon");
                iconKey.SetValue(null, $"\"{exePath}\",0");
                using var cmdKey = progKey.CreateSubKey(@"shell\open\command");
                cmdKey.SetValue(null, desiredCommand);
            }

            SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
        }
        catch (Exception ex)
        {
            RadioLog.Info($"注册 .drpack 文件关联跳过：{ex.Message}");
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        RadioLog.Error("未处理的界面异常", e.Exception);
        if (_settings is not null)
        {
            var appVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            UmamiTelemetry.TrackError(_settings, appVersion, e.Exception);
        }
        MessageBox.Show($"出错了：{e.Exception.Message}\n\n详情在日志里：{AppPaths.LogDirectory}",
            "次元电台", MessageBoxButton.OK, MessageBoxImage.Warning);

        // 界面异常不拖着整个进程崩掉，用户还能继续用别的页面。
        e.Handled = true;
    }

    private void OnHotkeyTriggered(string actionId)
    {
        switch (actionId)
        {
            case GlobalHotkeyManager.ActionTogglePanels:
                Host?.ToggleAllPanelsHidden();
                break;

            case GlobalHotkeyManager.ActionToggleLock:
                if (Host is { } host)
                {
                    var snapshots = host.PanelWindowSnapshots();
                    if (snapshots.Count > 0)
                    {
                        var allLocked = snapshots.All(s => s.Locked);
                        host.SetAllPanelsLocked(!allLocked);
                    }
                }
                break;

            case GlobalHotkeyManager.ActionToggleWallpaper:
                _runtime?.ToggleWallpaperPaused();
                break;

            case GlobalHotkeyManager.ActionToggleWindow:
                if (MainWindow is MainWindow main)
                {
                    if (main.IsVisible && main.WindowState != WindowState.Minimized)
                        main.HideToTray();
                    else
                        main.ShowFromTray();
                }
                break;
        }
    }

    private void RestartCurrentProcess()
    {
        // 先释放单实例互斥体，再拉起新进程，避免新进程撞锁直接退出。
        try
        {
            _instanceLock?.ReleaseMutex();
        }
        catch
        {
        }

        _instanceLock?.Dispose();
        _instanceLock = null;

        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory
            });
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeys?.Dispose();
        Hotkeys = null;
        Host?.Dispose();
        Host = null;
        _tray?.Dispose();
        Tray = null;
        _runtime?.Dispose();
        Runtime = null;
        base.OnExit(e);
    }
}
