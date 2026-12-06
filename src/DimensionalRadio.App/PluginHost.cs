using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Media;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Themes;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App;

/// <summary>
/// 插件宿主：持有已加载的插件、插件目录和信任表，负责安装、卸载、重载。
///
/// 插件不能直接摸数据库、不能碰壁纸后端 —— 想存东西只能通过自己的设置项。
/// </summary>
public sealed class PluginHost : IDisposable
{
    private readonly RadioRuntime _runtime;
    private readonly Dictionary<string, string> _trusted;
    private readonly AudioSpectrumService _audioSpectrum = new();

    /// <summary>供主程序页面直接复用共享频谱引擎，避免再开第二条 WASAPI 采集。</summary>
    internal bool ReadAudioSpectrum(Span<float> destination) => _audioSpectrum.ReadLevels(destination);

    public PluginHost(RadioRuntime runtime, string directory,
        IReadOnlyDictionary<string, string> trusted, PluginLoadResult result)
    {
        _runtime = runtime;
        Directory = directory;
        _trusted = new Dictionary<string, string>(trusted, StringComparer.OrdinalIgnoreCase);
        Loaded = result.Loaded;
        Rejected = result.Rejected;

        // 换歌/播放状态变化就喊面板重摆：跟随封面主色的频谱要跟着换颜色。
        runtime.StateChanged += (_, _) => RefreshPanels();
        // 换主题或样式包时同步广播桌面面板，让跟随程序主题的组件实时换装。
        App.ThemeChanged += OnThemeChanged;

        InitializePlugins();
    }

    private void OnThemeChanged() => RefreshPanels();

    /// <summary>
    /// 清单刷新后把登记的文件 MD5 并进信任表，返回有没有变化。
    /// 不并的话，新装的插件会被启动时那份旧表挡住，加载器直接拒绝。
    /// </summary>
    public bool Trust(IEnumerable<PluginEntry> entries)
    {
        var changed = false;

        foreach (var entry in entries)
        {
            if (entry.HasFile) changed |= Register(entry.File!, entry.FileMd5!);

            foreach (var dep in entry.Deps ?? [])
            {
                if (!string.IsNullOrWhiteSpace(dep.File) && !string.IsNullOrWhiteSpace(dep.Md5))
                    changed |= Register(dep.File, dep.Md5);
            }
        }

        return changed;
    }

    private bool Register(string file, string md5)
    {
        // 表里已经有的文件不覆盖：本地装的是什么就以什么为准。
        // 清单出了新版不该把手上这份挡在外面，升级由安装流程按真实文件重新登记。
        if (_trusted.ContainsKey(file)) return false;

        _trusted[file] = md5;
        return true;
    }

    /// <summary>本地文件变了（安装、卸载、重载）就通知界面刷新。</summary>
    public event Action? Changed;

    /// <summary>
    /// 卸载插件上下文之前的收口：放正在跑的插件调用退出（歌词广播取消搜词这类）。
    /// 不掐断的话，调用栈把插件实例钉住，上下文卸不掉，文件句柄放不开。
    /// </summary>
    public Action? OnBeforeUnload;

    /// <summary>
    /// 插件自己写了设置（频谱上点锁定这类）。参数是插件 id、设置项 key 和新值，
    /// 设置页开着时靠它把控件同步成实际状态。
    /// </summary>
    public event Action<string, string, string>? SettingChanged;

    /// <summary>插件写设置后的统一出口：重摆桌面面板、再广播给界面。</summary>
    private void NotifySettingChanged(string pluginId, string key, string value)
    {
        RefreshPanels(pluginId);
        SettingChanged?.Invoke(pluginId, key, value);
    }

    /// <summary>
    /// 喊桌面面板按当前设置重摆。不传 id 就是全体喊一遍。
    /// 播放状态变化这条触发链来自 SMTC 回调线程，WPF 窗口只认 UI 线程，统一甩回去再动。
    /// </summary>
    public void RefreshPanels(string? pluginId = null)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshPanelsCore(pluginId);
            return;
        }

        dispatcher.BeginInvoke(() => RefreshPanelsCore(pluginId));
    }

    private readonly List<System.Windows.Window> _hiddenWindows = [];

    /// <summary>是否处于一键隐藏全部挂件状态（临时态，不改写用户已开启的插件配置）。</summary>
    public bool PanelsTemporarilyHidden { get; private set; }

    /// <summary>一键隐藏或恢复所有桌面挂件窗口（含插件面板与主程序桌面歌词）。</summary>
    public void ToggleAllPanelsHidden()
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(ToggleAllPanelsHidden);
            return;
        }

        if (!PanelsTemporarilyHidden)
        {
            _hiddenWindows.Clear();
            foreach (System.Windows.Window win in app.Windows)
            {
                if (ReferenceEquals(win, app.MainWindow) || !win.IsVisible) continue;
                // 只收桌面挂件窗（不关正在弹着的模态对话框）
                if (win.Owner is not null) continue;
                win.Hide();
                _hiddenWindows.Add(win);
            }

            PanelsTemporarilyHidden = true;
            RadioLog.Info($"已一键隐藏 {_hiddenWindows.Count} 个桌面挂件");
        }
        else
        {
            PanelsTemporarilyHidden = false;
            foreach (var win in _hiddenWindows)
            {
                try { win.Show(); } catch { /* 窗口可能已随插件重载销毁 */ }
            }

            _hiddenWindows.Clear();
            RefreshPanelsCore();
            RadioLog.Info("已恢复全部桌面挂件");
        }
    }

    private void RefreshPanelsCore(string? pluginId = null)
    {
        if (PanelsTemporarilyHidden) return;

        foreach (var panel in DesktopPanels.Where(panel => pluginId is null || panel.Id == pluginId))
        {
            try
            {
                panel.RefreshPanel();
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"桌面面板 {panel.Name} 重摆失败", exception);
            }
        }
    }

    public string Directory { get; }

    /// <summary>卸载时没删掉、等下次启动补删的文件。文件还在，但逻辑上已经不算装着了。</summary>
    private IReadOnlySet<string> _pendingDelete = ReadPendingDelete();

    public IReadOnlyList<IRadioPlugin> Loaded { get; private set; }

    /// <summary>本地有、但没通过校验的文件。</summary>
    public IReadOnlyList<RejectedPlugin> Rejected { get; private set; }

    /// <summary>插件当前是否处于启用状态。未声明 enabled 设置的插件默认启用，设为 0 即停用。</summary>
    public bool IsPluginEnabled(string pluginId)
    {
        var value = GetSetting(pluginId, "enabled");
        if (string.IsNullOrEmpty(value))
        {
            var declared = Loaded.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.Ordinal))
                ?.Settings.FirstOrDefault(s => s.Key == "enabled")?.DefaultValue;
            value = string.IsNullOrEmpty(declared) ? "1" : declared;
        }

        return value is not ("0" or "false" or "False");
    }

    /// <summary>插件启停切换后通知所有监听者（歌词板、场景库、正在播放页）即时刷新。</summary>
    internal void NotifyPluginsStateChanged() => Changed?.Invoke();

    public IReadOnlyList<IVideoSourcePlugin> VideoSources =>
        Loaded.OfType<IVideoSourcePlugin>().Where(p => IsPluginEnabled(p.Id)).ToArray();

    /// <summary>歌词源，可以并存好几个：换歌广播人人都收，自动模式优先 QQ 音乐。</summary>
    public IReadOnlyList<ILyricsPlugin> LyricsPlugins =>
        Loaded.OfType<ILyricsPlugin>().Where(p => IsPluginEnabled(p.Id)).ToArray();

    /// <summary>会把字幕文件解析成歌词的插件，和歌词插件互相独立，可以一个都没有。</summary>
    public IEnumerable<ILyricsImporter> LyricsImporters =>
        Loaded.OfType<ILyricsImporter>().Where(p => IsPluginEnabled(p.Id));

    /// <summary>
    /// 歌词偏移插件。偏移是全局一个值，装了多个也只认第一个 —— 调时间轴不需要两份答案。
    /// </summary>
    public ILyricsTimingPlugin? LyricsTiming =>
        Loaded.OfType<ILyricsTimingPlugin>().FirstOrDefault(p => IsPluginEnabled(p.Id));

    /// <summary>桌面美化面板插件，宿主只在启动、重载、设置保存后喊它们一声（开关由插件自己读 enabled 处理显隐）。</summary>
    public IReadOnlyList<IDesktopPanelPlugin> DesktopPanels => Loaded.OfType<IDesktopPanelPlugin>().ToArray();

    /// <summary>想在桌面上画歌词的面板插件，宿主每帧把歌词状态推给它们。</summary>
    public IReadOnlyList<ILyricsPanelPlugin> LyricsPanels =>
        Loaded.OfType<ILyricsPanelPlugin>().Where(p => IsPluginEnabled(p.Id)).ToArray();

    /// <summary>位置锁定纳入统一管理的桌面面板，窗口注册表和全体锁定指令都发给它们。</summary>
    public IReadOnlyList<ILockablePanelPlugin> LockablePanels =>
        Loaded.OfType<ILockablePanelPlugin>().ToArray();

    /// <summary>窗口注册表里的一行：哪个插件的哪个窗口、锁没锁、在哪。</summary>
    public sealed record ManagedPanelWindowSnapshot(
        string PluginId, string PluginName, string Title, bool Locked, PanelBounds Bounds);

    /// <summary>
    /// 窗口注册表快照：所有纳入管理面板的当前窗口。实时读自插件实例，不存副本，
    /// 插件一重摆这里自然就是新的。给"看看桌面上有哪些挂件、锁没锁、在哪"的界面或日志用。
    /// </summary>
    public IReadOnlyList<ManagedPanelWindowSnapshot> PanelWindowSnapshots() =>
    [
        .. LockablePanels.SelectMany(plugin => plugin.ManagedWindows.Select(window =>
            new ManagedPanelWindowSnapshot(plugin.Id, plugin.Name, window.Title, window.Locked, window.Bounds)))
    ];

    /// <summary>
    /// 给所有纳入管理的面板窗口下发锁定/解锁，返回实际改变了状态的窗口数。
    /// 插件收到指令按自家链路保存（写 locked 设置键），状态通报顺着设置链流回来。
    /// </summary>
    public int SetAllPanelsLocked(bool locked)
    {
        var changed = 0;

        foreach (var window in LockablePanels.SelectMany(plugin => plugin.ManagedWindows))
        {
            try
            {
                if (window.Locked == locked) continue;

                window.SetLocked(locked);
                changed++;
            }
            catch (Exception exception)
            {
                RadioLog.Warn("下发挂件锁定指令失败", exception);
            }
        }

        RadioLog.Info($"全体挂件{(locked ? "锁定" : "解锁")}：改了 {changed} 个窗口");
        return changed;
    }

    /// <summary>
    /// 声明了开源库的插件，按插件分好组。开源许可窗口拿它画"插件使用的开源项目"：
    /// 分组头是插件自己的作者、版本、分发许可和 SDK 版本，下面每个库是谁带进来的、
    /// 用的什么协议一目了然。全部读程序集元数据，不依赖仓库清单。
    /// </summary>
    public IReadOnlyList<PluginOssGroup> OpenSourceGroups =>
        Loaded.OfType<IOpenSourcePlugin>()
            .Select(plugin =>
            {
                var assembly = plugin.GetType().Assembly;
                var author = assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? string.Empty;
                var license = LicenseOf(plugin);
                var sdkVersion = assembly.GetReferencedAssemblies()
                    .FirstOrDefault(name => name.Name == PluginLoader.ContractAssemblyName)?.Version?.ToString(3);

                var parts = new List<string>();
                if (author.Length > 0) parts.Add(author);
                parts.Add($"v{plugin.Version}");
                if (license.Length > 0) parts.Add(license);
                if (sdkVersion is not null) parts.Add($"基于 SDK v{sdkVersion}");

                return new PluginOssGroup(plugin.Name, string.Join(" · ", parts),
                    plugin.OpenSourceNotices
                        .Select(notice => new OpenSourceEntry(notice.Name, notice.Version, notice.License, notice.Url, notice.Usage))
                        .ToArray());
            })
            .ToArray();

    /// <summary>致谢与版权弹窗里的一条已加载插件署名。</summary>
    public sealed record PluginCreditEntry(
        string Name,
        string Version,
        string Author,
        string Copyright,
        string License,
        string Homepage)
    {
        public bool HasHomepage => !string.IsNullOrWhiteSpace(Homepage);

        public string MetaLine
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(Author)) parts.Add(Author);
                if (!string.IsNullOrWhiteSpace(Copyright)) parts.Add(Copyright);
                if (!string.IsNullOrWhiteSpace(License)) parts.Add(License);
                return string.Join(" · ", parts);
            }
        }
    }

    /// <summary>所有已加载插件的作者与版权汇总，供「关于 → 致谢与版权」展示。</summary>
    public IReadOnlyList<PluginCreditEntry> PluginCredits =>
        Loaded
            .Select(plugin => new PluginCreditEntry(
                plugin.Name,
                plugin.Version,
                AuthorOf(plugin),
                CopyrightOf(plugin),
                LicenseOf(plugin),
                HomepageOf(plugin)))
            .ToArray();

    /// <summary>已加载插件提交的隐私政策与使用协议条目。</summary>
    public sealed record PluginLegalEntry(
        string Name,
        string Version,
        string Author,
        string? PrivacyPolicy,
        string? TermsOfUse);

    /// <summary>汇总已加载且声明了隐私政策或使用协议的插件，未安装或未声明的不在其中。</summary>
    public IReadOnlyList<PluginLegalEntry> PluginLegalNotices =>
        Loaded.OfType<ILegalNoticePlugin>()
            .Select(plugin => new PluginLegalEntry(
                plugin.Name,
                plugin.Version,
                AuthorOf(plugin),
                string.IsNullOrWhiteSpace(plugin.PrivacyPolicy) ? null : plugin.PrivacyPolicy.Trim(),
                string.IsNullOrWhiteSpace(plugin.TermsOfUse) ? null : plugin.TermsOfUse.Trim()))
            .Where(entry => entry.PrivacyPolicy is not null || entry.TermsOfUse is not null)
            .ToArray();

    /// <summary>读插件作者：优先契约属性，留空则回退读程序集 Company/Authors。</summary>
    public static string AuthorOf(IRadioPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Author)) return plugin.Author.Trim();
        return plugin.GetType().Assembly.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company?.Trim() ?? string.Empty;
    }

    /// <summary>读插件版权声明：优先契约属性，留空则回退读程序集 Copyright。</summary>
    public static string CopyrightOf(IRadioPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Copyright)) return plugin.Copyright.Trim();
        return plugin.GetType().Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright?.Trim() ?? string.Empty;
    }

    /// <summary>读插件主页：优先契约属性，留空则回退读程序集 PluginHomepage 元数据。</summary>
    public static string HomepageOf(IRadioPlugin plugin)
    {
        if (!string.IsNullOrWhiteSpace(plugin.Homepage)) return plugin.Homepage.Trim();
        return plugin.GetType().Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "PluginHomepage")?.Value?.Trim() ?? string.Empty;
    }

    /// <summary>
    /// 读插件程序集上 SDK 注入的分发许可（清单条目另走 License 字段）。
    /// 没声明就空字符串，界面不要画出空标签。
    /// </summary>
    public static string LicenseOf(IRadioPlugin plugin) =>
        plugin.GetType().Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "PluginLicense")?.Value ?? string.Empty;

    /// <summary>读插件设置页最底部注脚（如第三方数据来源归属），没声明就空字符串。</summary>
    public static string FooterOf(IRadioPlugin plugin) =>
        plugin.GetType().Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "PluginFooter")?.Value?.Trim() ?? string.Empty;

    /// <summary>读某个插件的一项设置，跟插件内部拿到的是同一个值。宿主靠它知道要不要开桌面歌词。</summary>
    public string GetSetting(string pluginId, string key)
    {
        var plugin = Loaded.FirstOrDefault(item => string.Equals(item.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        var fallback = plugin?.Settings.FirstOrDefault(setting => setting.Key == key)?.DefaultValue ?? string.Empty;

        return _runtime.Settings.GetPluginValue(pluginId, key, fallback);
    }

    /// <summary>
    /// 本地这个清单条目是什么状态：装没装、有没有更新。
    /// 外部运行时（libmpv 这种）读不到版本号，只能拿文件 MD5 跟仓库登记的对；
    /// 自己编译的插件带程序集版本，还是按版本号比。
    /// </summary>
    public (bool Installed, bool UpdateAvailable) LocalState(PluginEntry entry)
    {
        // 样式包是一整个目录，按 theme.json 在不在判断；包里写了版本号就拿来比更新。
        if (entry.Kind == "theme")
        {
            var themeDir = ThemeDirectory(entry);
            var manifest = Path.Combine(themeDir, ThemePackageLoader.ManifestName);

            if (!File.Exists(manifest) || _pendingDelete.Contains(manifest)) return (false, false);

            return (true, PluginVersions.IsNewer(entry.Version, ThemePackageLoader.Load(themeDir)?.Version));
        }

        if (!entry.HasFile) return (false, false);

        var path = Path.Combine(entry.IsTool ? entry.ToolDirectory : Directory, entry.File!);

        // 卸了但文件还被占着、只记了待删的，按已经卸掉算：别再挂"已安装"，更别提示有更新。
        if (_pendingDelete.Contains(path)) return (false, false);

        if (entry.IsTool)
        {
            var md5 = LocalFileMd5(entry);
            if (md5 is null) return (false, false);

            var matches = string.Equals(md5, entry.FileMd5, StringComparison.OrdinalIgnoreCase);
            return (true, !matches);
        }

        if (!File.Exists(path)) return (false, false);

        var loaded = Loaded.FirstOrDefault(plugin => plugin.Id == entry.Id)?.Version;
        var newer = PluginVersions.IsNewer(entry.Version, loaded);
        RadioLog.Info($"[插件状态] {entry.Id}: 清单 v{entry.Version} / 本地实例 v{loaded ?? "未找到"} / Loaded=[{string.Join(", ", Loaded.Select(p => $"{p.Id}@{p.Version}"))}] → {(newer ? "有更新" : "最新")}");
        return (true, newer);
    }

    /// <summary>
    /// 本地这个插件文件的 MD5。工具和运行时装在自己目录，插件装插件目录。
    /// 文件不在、或者清单没写文件名，返回 null。
    /// </summary>
    public string? LocalFileMd5(PluginEntry entry)
    {
        if (!entry.HasFile) return null;

        var path = Path.Combine(entry.IsTool ? entry.ToolDirectory : Directory, entry.File!);
        if (!File.Exists(path)) return null;

        // 缓存跟着修改时间走：插件目录里换个 DLL，下次刷新就能看出来。
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_md5Cache.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Hash;

        var hash = Md5Of(path);
        _md5Cache[path] = new CachedHash(stamp, hash);
        return hash;
    }

    private static string Md5Of(string path) =>
        Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    /// <summary>文件 MD5 按修改时间缓一下，省得每次筛列表都重读一遍几十 MB 的依赖。</summary>
    private readonly Dictionary<string, CachedHash> _md5Cache = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CachedHash(DateTime Stamp, string Hash);

    public async Task InstallAsync(PluginEntry entry, IProgress<double>? progress = null)
    {
        var installer = new PluginInstaller();

        // 样式包装到 themes 下的独立目录，走样式包自己的解压（原子替换、校验清单）。
        if (entry.Kind == "theme")
        {
            var archive = await installer.DownloadArchiveAsync(entry, progress);

            try
            {
                new ThemePackageStore().Install(archive, entry.Id);
            }
            catch (ThemePackageException exception)
            {
                throw new PluginInstallException(exception.Message);
            }
            finally
            {
                if (File.Exists(archive)) File.Delete(archive);
            }

            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return;
        }

        // 工具和运行时装到各自目录，不进插件目录、不参与加载；装完也要通知界面刷新状态。
        if (entry.IsTool)
        {
            await installer.InstallAsync(entry, entry.ToolDirectory, progress);
            installer.ClearPending(entry, entry.ToolDirectory);
            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return;
        }

        // 先让每个插件收尾退订，再卸上下文 —— 插件实例订着宿主的长寿命事件时
        // 引用链不断，collectible 上下文被钉住，GC 收不掉，文件句柄放不开。
        OnBeforeUnload?.Invoke();
        foreach (var plugin in Loaded) TryShutdown(plugin);
        Loaded = [];
        Rejected = [];
        PluginLoader.Unload();

        try
        {
            await installer.InstallAsync(entry, Directory, progress);
        }
        catch
        {
            // 装失败也得把插件恢复回来，别让界面落进"插件全没了"的状态。
            Reload();
            throw;
        }

        // 装回来就把之前记的待删路径划掉，不然下次启动会把这刚装的文件又删了。
        installer.ClearPending(entry, Directory);

        // 信任表按盘上真实的东西记，升级之后本地这份才算数。
        TrustInstalled(entry);

        Reload();
    }

    /// <summary>刚装好的文件逐个算 MD5 登记进信任表，覆盖旧值。</summary>
    private void TrustInstalled(PluginEntry entry)
    {
        var names = new List<string>();
        if (entry.HasFile) names.Add(entry.File!);
        if (entry.Deps is not null) names.AddRange(entry.Deps.Select(dep => dep.File));

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            var path = Path.Combine(Directory, name);
            if (File.Exists(path)) files[name] = Md5Of(path);
        }

        if (files.Count == 0) return;

        foreach (var (name, hash) in files) _trusted[name] = hash;

        PluginIndexCache.Merge(files);
    }

    /// <summary>返回 false 表示有文件被占用，只记了待删、下次启动才彻底清掉。</summary>
    public bool Uninstall(PluginEntry entry)
    {
        var installer = new PluginInstaller();

        // 样式包整目录删，删不掉的文件留给待删清单。
        if (entry.Kind == "theme")
        {
            var themeDir = ThemeDirectory(entry);
            var themeClean = installer.UninstallDirectory(themeDir);

            if (!themeClean && System.IO.Directory.Exists(themeDir))
                installer.MarkForDelete(System.IO.Directory.EnumerateFiles(themeDir, "*", SearchOption.AllDirectories));

            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return themeClean;
        }

        if (entry.IsTool)
        {
            var toolClean = installer.Uninstall(entry, entry.ToolDirectory);

            // 运行时的 DLL 常被后台占着，删不掉就先记下，下次启动补删。
            if (!toolClean) installer.MarkForDelete(entry, entry.ToolDirectory);

            _pendingDelete = ReadPendingDelete();
            Changed?.Invoke();
            return toolClean;
        }

        // 断开引用再卸上下文，尽量把文件句柄放开。
        // 卸载是全体回收（依赖 DLL 共享一个上下文），先让每个插件收尾关窗口、停任务。
        OnBeforeUnload?.Invoke();
        foreach (var plugin in Loaded) TryShutdown(plugin);
        Loaded = [];
        Rejected = [];
        PluginLoader.Unload();

        var clean = installer.Uninstall(entry, Directory);

        if (!clean) installer.MarkForDelete(entry, Directory);

        Reload();
        return clean;
    }

    /// <summary>插件收尾出错只记日志，不能影响卸载。</summary>
    private static void TryShutdown(IRadioPlugin plugin)
    {
        try
        {
            plugin.Shutdown();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"[插件] {plugin.Id} 收尾出错", exception);
        }
    }

    /// <summary>重新扫描目录并加载。装完、卸完都走这里。</summary>
    public void Reload()
    {
        _pendingDelete = ReadPendingDelete();
        var result = PluginLoader.LoadAll(Directory, _trusted, _pendingDelete,
            skipVerification: _runtime.Settings.AllowUnverifiedPlugins);
        Loaded = result.Loaded;
        Rejected = result.Rejected;

        InitializePlugins();

        // 面板插件重载后按设置重新上桌（旧实例的窗口随进程内旧引用一起被丢弃）。
        foreach (var panel in DesktopPanels)
        {
            try
            {
                panel.RefreshPanel();
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"桌面面板 {panel.Name} 重载失败", exception);
            }
        }

        Changed?.Invoke();
    }

    /// <summary>样式包装在哪：themes 下一个 id 一个目录。</summary>
    private static string ThemeDirectory(PluginEntry entry) =>
        Path.Combine(AppPaths.ThemeDirectory, AppPaths.SanitizeName(entry.Id, "theme"));

    private static IReadOnlySet<string> ReadPendingDelete()
    {
        var path = AppPaths.PendingDeletePath;

        if (!File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            return File.ReadAllLines(path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Dispose()
    {
        App.ThemeChanged -= OnThemeChanged;
        _audioSpectrum.Dispose();
    }

    private void InitializePlugins()
    {
        foreach (var plugin in Loaded)
        {
            try
            {
                plugin.Initialize(new Context(_runtime, plugin, this));
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"插件「{plugin.Id}」初始化失败", exception);
            }
        }
    }

    private sealed class Context(RadioRuntime runtime, IRadioPlugin plugin, PluginHost host) : IPluginContext
    {
        public string GetSetting(string key)
        {
            var fallback = plugin.Settings.FirstOrDefault(setting => setting.Key == key)?.DefaultValue ?? string.Empty;
            return runtime.Settings.GetPluginValue(plugin.Id, key, fallback);
        }

        public void SetSetting(string key, string value)
        {
            // 先进内存再落盘，最后统一走宿主的通知：重摆面板 + 同步设置页。
            runtime.Settings.SetPluginValue(plugin.Id, key, value);
            runtime.SavePluginSettings();
            host.NotifySettingChanged(plugin.Id, key, value);
        }

        public byte[]? GetCoverImage() => runtime.State.Playback.Artwork;

        public string? GetCoverAccent() => CoverAccentExtractor.ExtractHex(runtime.State.Playback.Artwork);

        public string GetThemeAccent()
        {
            // 主题强调色是 App 资源里的 SolidColorBrush，取出来转成 hex 给插件。
            if (System.Windows.Application.Current?.TryFindResource("AccentBrush") is not SolidColorBrush brush)
                return "#FFFFFF";

            var color = brush.Color;
            return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }

        public ThemePalette? GetThemePalette() => App.CurrentThemePalette;

        public PlaybackInfo? GetPlayback()
        {
            var playback = runtime.State.Playback;
            if (!playback.HasSession) return null;

            var position = DimensionalRadio.Core.Models.PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);
            return new PlaybackInfo(
                playback.HasSession,
                playback.IsPlaying,
                playback.Title,
                playback.Artist,
                playback.Album,
                position,
                playback.DurationSeconds);
        }

        public void SendMediaCommand(MediaCommand command, double? seekSeconds = null)
        {
            _ = SendMediaCommandAsync(command, seekSeconds);
        }

        public bool ReadAudioSpectrum(Span<float> destination) => host._audioSpectrum.ReadLevels(destination);

        private async Task SendMediaCommandAsync(MediaCommand command, double? seekSeconds)
        {
            try
            {
                switch (command)
                {
                    case MediaCommand.PlayPause: await runtime.TryPlayPauseAsync(); break;
                    case MediaCommand.Previous: await runtime.TryPreviousAsync(); break;
                    case MediaCommand.Next: await runtime.TryNextAsync(); break;
                    case MediaCommand.Seek when seekSeconds is { } seconds: await runtime.TrySeekAsync(seconds); break;
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"[{plugin.Id}] 播控指令 {command} 失败", exception);
            }
        }

        public void Log(string message) => RadioLog.Info($"[{plugin.Id}] {message}");
    }
}
