using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.ViewModels;

/// <summary>
/// 插件中心瀑布里的一张卡片。两种来源：仓库清单条目（有安装/更新/卸载），
/// 或者本地已加载但清单里没有的插件（只展示，注明"本地插件"）。
/// </summary>
public sealed partial class PluginItemVm : ObservableObject
{
    public PluginItemVm(PluginEntry entry, bool installed, bool updateAvailable)
    {
        Entry = entry;
        _installed = installed;
        _updateAvailable = updateAvailable;
    }

    /// <summary>本地卡片：宿主加载成功、清单里没有。没有装卸按钮，只是让大家知道它在跑。</summary>
    public PluginItemVm(string name, string version, string description, string author, string license)
        : this(new PluginEntry(SanitizeId(name), name, description, author, version, "plugin", string.Empty),
            installed: true, updateAvailable: false)
    {
        _isLocal = true;
        _license = license;
    }

    private static string SanitizeId(string name) =>
        "local-" + string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    public PluginEntry Entry { get; }

    [ObservableProperty] private bool _installed;

    /// <summary>安装/更新过程中锁住按钮。进度不在这儿显示，走右下角浮窗。</summary>
    [ObservableProperty] private bool _installing;

    /// <summary>清单里的版本比本地新，或者本地文件跟仓库登记的对不上。</summary>
    [ObservableProperty] private bool _updateAvailable;

    /// <summary>本地插件没有装卸流程，按钮整个藏掉。</summary>
    [ObservableProperty] private bool _isLocal;

    /// <summary>分发许可：清单条目走 license 字段，本地插件读程序集上的声明。</summary>
    [ObservableProperty] private string _license = string.Empty;

    /// <summary>已加载且包含常规设置项时填入插件 Id，供卡片右上角小齿轮直达设置。</summary>
    public string? LoadedPluginId { get; init; }

    public bool HasSettings => LoadedPluginId is not null;

    public bool ShowAction => !IsLocal;

    public bool CanAct => !Installing;

    public string Name => Entry.Name;

    /// <summary>卡片右上角的徽章：清单插件标分类，本地插件直接标"本地插件"。</summary>
    public string KindBadge => IsLocal ? "本地插件" : Entry.KindText;

    /// <summary>按插件分类匹配的 Segoe MDL2 图标，供左侧列表与右侧详情头展示。</summary>
    public string KindGlyph => Entry.Kind switch
    {
        "wallpaper" => "\uE714",
        "work" => "\uE8F1",
        "lyrics" => "\uE8D6",
        "theme" => "\uE790",
        "runtime" or "tool" => "\uE90F",
        _ => "\uEA86"
    };

    /// <summary>安装或更新时用强调色主按钮，卸载用轻量次按钮。</summary>
    public bool IsPrimaryAction => !Installed || UpdateAvailable;

    public bool HasHomepage => !string.IsNullOrWhiteSpace(Entry.Homepage);

    public bool HasLegalNotice => Entry.HasLegalNotice;

    /// <summary>仓库清单标记为推荐的插件显示"推荐"标签并排在前面。</summary>
    public bool IsRecommended => !IsLocal && Entry.Recommended;

    /// <summary>外部引导跳转（如缺少在线歌词）时高亮该插件卡片。</summary>
    [ObservableProperty] private bool _isHighlighted;

    public string Description => Entry.Description;
    public string Author => Entry.Author;
    public string Notes => Entry.Notes ?? string.Empty;

    /// <summary>清单没写更新说明时不要弹空 ToolTip。</summary>
    public bool HasNotes => Notes.Length > 0;

    /// <summary>卡片底部那行版本号：清单插件标发布版，本地插件标本地版。</summary>
    public string VersionText => IsLocal ? $"本地 v{Entry.Version}" : $"发布 v{Entry.Version}";

    /// <summary>作者行：作者 · 版本 · 许可。清单条目没写许可就不画这一段。</summary>
    public string AuthorLine
    {
        get
        {
            var author = Author.Length > 0 ? $"{Author} · " : string.Empty;
            var license = string.IsNullOrWhiteSpace(License) ? string.Empty : $" · {License}";

            return $"{author}{VersionText}{license}";
        }
    }

    public string StatusText => IsLocal
        ? "已加载"
        : Installing
            ? "处理中…"
            : UpdateAvailable ? "有更新"
            : Installed ? "已安装"
            : "未安装";

    public string ActionText => Installing
        ? "处理中…"
        : UpdateAvailable ? "更新"
        : Installed ? "卸载"
        : Entry.CanDownload ? "安装" : "打开页面";

    partial void OnInstallingChanged(bool value)
    {
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CanAct));
    }
}

/// <summary>
/// 插件中心：只负责插件本身的发现、下载和更新。
///
/// 插件提供的能力（比如搜视频、下视频）由各自的界面承接，这里不掺和 ——
/// 放这儿的话每加一个插件就得改一次这个页面。
/// </summary>
public partial class PluginCenterViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private readonly DownloadCenter _downloads;
    private readonly HashSet<string> _busyPluginIds = new(StringComparer.OrdinalIgnoreCase);
    private string _lastRejectedSignature = string.Empty;
    private PluginMirror? _loadedMirror;
    private string? _highlightedPluginId;

    [ObservableProperty] private string _highlightBannerText = string.Empty;
    public bool ShowHighlightBanner => !string.IsNullOrWhiteSpace(HighlightBannerText);
    partial void OnHighlightBannerTextChanged(string value) => OnPropertyChanged(nameof(ShowHighlightBanner));

    [RelayCommand]
    private void DismissHighlight()
    {
        _highlightedPluginId = null;
        HighlightBannerText = string.Empty;
        ApplyFilter();
    }

    /// <summary>从其他页面引导来安装指定插件时调用：切到全部并高亮置顶该插件卡片。</summary>
    public void HighlightPlugin(string pluginId, string hint)
    {
        _highlightedPluginId = pluginId;
        HighlightBannerText = hint;
        SearchText = string.Empty;
        KindFilter = "全部";
        ApplyFilter();
        Refresh();
    }

    public PluginCenterViewModel(RadioRuntime runtime, PluginHost host, DownloadCenter downloads)
    {
        _runtime = runtime;
        _host = host;
        _downloads = downloads;

        SyncRejected(host.Rejected);

        // 装完、卸完宿主会重载，这里跟着刷新本地状态。
        host.Changed += RefreshLocalState;
    }

    private void RefreshLocalState()
    {
        SyncRejected(_host.Rejected);
        ApplyFilter();
    }

    private void SyncRejected(IReadOnlyList<RejectedPlugin> rejected)
    {
        Rejected = rejected;
        HasRejected = rejected.Count > 0;

        // 拒绝列表内容变了（比如新冒出报错）才重新显示横幅；用户叉掉之后不反复弹。
        var signature = string.Join('|', rejected.Select(r => $"{r.FileName}:{r.Reason}"));
        if (!string.Equals(signature, _lastRejectedSignature, StringComparison.Ordinal))
        {
            _lastRejectedSignature = signature;
            if (HasRejected) RejectedDismissed = false;
        }

        OnPropertyChanged(nameof(RejectedSummary));
        OnPropertyChanged(nameof(ShowRejectedBanner));
    }

    /// <summary>点已安装插件卡片右上角小齿轮，跳到「设置 → 插件」并展开对应卡片。</summary>
    public event EventHandler<string>? OpenPluginSettingsRequested;

    [RelayCommand]
    private void OpenSettings(PluginItemVm? item)
    {
        if (item?.LoadedPluginId is { Length: > 0 } id)
            OpenPluginSettingsRequested?.Invoke(this, id);
    }

    private string? FindConfigurablePluginId(PluginEntry entry)
    {
        var loaded = _host.Loaded.FirstOrDefault(p =>
            string.Equals(p.Id, entry.Id, StringComparison.OrdinalIgnoreCase) ||
            (entry.HasFile && string.Equals(Path.GetFileName(p.GetType().Assembly.Location), entry.File, StringComparison.OrdinalIgnoreCase)));
        if (loaded is null) return null;

        return loaded.Settings.Any(s => s.Category != DimensionalRadio.Plugins.PluginSettingCategory.Developer)
            ? loaded.Id
            : null;
    }

    /// <summary>本地没通过校验的文件，界面要列出来并标记禁止载入。</summary>
    [ObservableProperty] private IReadOnlyList<RejectedPlugin> _rejected = [];

    [ObservableProperty] private bool _hasRejected;
    [ObservableProperty] private bool _rejectedDismissed;
    [ObservableProperty] private bool _rejectedExpanded;

    public bool ShowRejectedBanner => HasRejected && !RejectedDismissed;

    public string RejectedSummary => $"有 {Rejected.Count} 个插件文件未通过检查（已禁止载入）";

    public string RejectedToggleText => RejectedExpanded ? "收起" : "查看详情";

    partial void OnRejectedDismissedChanged(bool value) => OnPropertyChanged(nameof(ShowRejectedBanner));

    partial void OnRejectedExpandedChanged(bool value) => OnPropertyChanged(nameof(RejectedToggleText));

    [RelayCommand]
    private void ToggleRejectedExpanded() => RejectedExpanded = !RejectedExpanded;

    [RelayCommand]
    private void DismissRejected()
    {
        RejectedDismissed = true;
        RejectedExpanded = false;
    }

    /// <summary>开发者选项：开着时插件中心常驻提示，来源校验是关着的。</summary>
    [ObservableProperty] private bool _developerMode;

    /// <summary>开发者模式横幅上的快捷入口：直接开插件目录，扔 DLL 进去省得自己翻路径。</summary>
    [RelayCommand]
    private void OpenPluginDirectory()
    {
        Directory.CreateDirectory(AppPaths.PluginDirectory);
        Process.Start(new ProcessStartInfo { FileName = AppPaths.PluginDirectory, UseShellExecute = true });
    }

    // ---------- 可安装的插件清单 ----------

    [ObservableProperty] private ObservableCollection<PluginEntry> _plugins = [];

    /// <summary>过滤之后真正显示的列表。搜索和分类都作用在它身上。</summary>
    [ObservableProperty] private ObservableCollection<PluginItemVm> _displayed = [];

    /// <summary>右侧详情面板当前选中的插件。</summary>
    [ObservableProperty] private PluginItemVm? _selectedPlugin;

    public bool HasSelectedPlugin => SelectedPlugin is not null;

    partial void OnSelectedPluginChanged(PluginItemVm? value) => OnPropertyChanged(nameof(HasSelectedPlugin));

    [RelayCommand]
    private void SelectKind(string? kind)
    {
        if (!string.IsNullOrWhiteSpace(kind)) KindFilter = kind;
    }

    [RelayCommand]
    private void OpenHomepage(PluginItemVm? item)
    {
        if (item is not null && !string.IsNullOrWhiteSpace(item.Entry.Homepage))
            Shell.OpenUrl(item.Entry.Homepage);
    }

    [RelayCommand]
    private void OpenPluginDevGuide() =>
        Shell.OpenUrl("https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/sdk/README.md");

    [RelayCommand]
    private void ViewLegalNotice(PluginItemVm? item)
    {
        if (item is null || !item.HasLegalNotice) return;

        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Entry.TermsOfUse))
            sections.Add($"## 使用协议\n\n{item.Entry.TermsOfUse.Trim()}");
        if (!string.IsNullOrWhiteSpace(item.Entry.PrivacyPolicy))
            sections.Add($"## 隐私政策\n\n{item.Entry.PrivacyPolicy.Trim()}");

        var content = $"# {item.Name} · 协议与隐私说明\n\n" + string.Join("\n\n---\n\n", sections);
        var window = new TextContentWindow($"「{item.Name}」协议与隐私说明", content);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        window.ShowDialog();
    }

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _kindFilter = "全部";

    public IReadOnlyList<string> Kinds { get; } = ["全部", "壁纸源", "作品源", "歌词源", "样式包", "扩展功能"];

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnKindFilterChanged(string value) => ApplyFilter();

    /// <summary>
    /// 按名字、描述、id 找，再按种类筛。本地已加载但清单里没有的插件也拼进瀑布，
    /// 标着"本地插件"，跟清单卡片一起走搜索和过滤。
    /// </summary>
    private void ApplyFilter()
    {
        // 开发者选项横幅跟着每一刷走：开关切换、装卸插件都会走到这。
        DeveloperMode = _runtime.Settings.AllowUnverifiedPlugins;

        // 清单在手才能判断"不在清单"；仓库没读过来时不猜，避免把正常插件误标成本地的。
        var known = Plugins.Select(plugin => plugin.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var locals = Plugins.Count == 0
            ? []
            : _host.Loaded
                .Where(plugin => !known.Contains(plugin.Id))
                .Select(plugin => new PluginItemVm(plugin.Name, plugin.Version, plugin.Description,
                    PluginHost.AuthorOf(plugin), PluginHost.LicenseOf(plugin))
                {
                    LoadedPluginId = plugin.Settings.Any(s => s.Category != DimensionalRadio.Plugins.PluginSettingCategory.Developer)
                        ? plugin.Id
                        : null
                })
                .ToList();

        var text = SearchText.Trim();
        var kind = KindFilter;

        bool Matches(string name, string description, string id, string kindText) =>
            (string.IsNullOrEmpty(text)
             || name.Contains(text, StringComparison.OrdinalIgnoreCase)
             || description.Contains(text, StringComparison.OrdinalIgnoreCase)
             || id.Contains(text, StringComparison.OrdinalIgnoreCase))
            && (kind == "全部" || kindText == kind);

        var builtinPack = CreateBuiltinClassicWorkPack();
        var allEntries = builtinPack is not null && !known.Contains(builtinPack.Id)
            ? Plugins.Concat([builtinPack]).ToArray()
            : Plugins.ToArray();

        var cards = allEntries
            .Where(plugin => Matches(plugin.Name, plugin.Description, plugin.Id, plugin.KindText))
            .Select(plugin =>
            {
                var isBuiltinPack = IsBuiltinWorkPack(plugin);
                var (installed, updateAvailable) = isBuiltinPack
                    ? BuiltinWorkPackState(plugin)
                    : _host.LocalState(plugin);
                return new PluginItemVm(plugin, installed, updateAvailable)
                {
                    Installing = _busyPluginIds.Contains(plugin.Id),
                    License = plugin.License ?? string.Empty,
                    LoadedPluginId = installed ? FindConfigurablePluginId(plugin) : null,
                    IsHighlighted = !string.IsNullOrWhiteSpace(_highlightedPluginId) &&
                                    string.Equals(plugin.Id, _highlightedPluginId, StringComparison.OrdinalIgnoreCase)
                };
            })
            .Concat(locals.Where(card => Matches(card.Name, card.Description, card.Entry.Id, card.Entry.KindText)))
            .OrderByDescending(item => item.IsHighlighted)
            .ThenByDescending(item => item.IsRecommended);

        var previousSelectedId = SelectedPlugin?.Entry.Id;
        Displayed = new ObservableCollection<PluginItemVm>(cards);
        HasPlugins = Displayed.Count > 0;
        ShowPlaceholder = !HasPlugins && !IsLoading;
        OnPropertyChanged(nameof(ShowPluginList));

        // 保持当前选中插件；如果是外部引导高亮则自动切到目标插件，否则落到第一项。
        SelectedPlugin = (!string.IsNullOrWhiteSpace(_highlightedPluginId)
                ? Displayed.FirstOrDefault(item => string.Equals(item.Entry.Id, _highlightedPluginId, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? (previousSelectedId is not null
                ? Displayed.FirstOrDefault(item => string.Equals(item.Entry.Id, previousSelectedId, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? Displayed.FirstOrDefault();

        var total = allEntries.Length + locals.Count;
        var updates = Displayed.Count(item => item.UpdateAvailable);

        StatusText = HasPlugins
            ? Displayed.Count == total
                ? $"共 {total} 个插件" + (updates > 0 ? $" · {updates} 个可更新" : string.Empty)
                : $"{Displayed.Count} / {total} 个"
            : "没有匹配的插件";
    }
    [ObservableProperty] private string _statusText = "正在读取插件仓库…";
    [ObservableProperty] private bool _hasPlugins;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private bool _showPlaceholder;

    public bool ShowPluginList => HasPlugins && !IsLoading;

    partial void OnHasPluginsChanged(bool value) => OnPropertyChanged(nameof(ShowPluginList));
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowPluginList));

    public void Refresh()
    {
        // 同一条线路只读一次；在设置里换了镜像，下次进来会自动重读。
        var mirror = _runtime.Settings.PluginMirror;
        if (_loadedMirror == mirror) return;

        _loadedMirror = mirror;
        _ = LoadPluginsAsync(mirror);
    }

    private static bool IsBuiltinWorkPack(PluginEntry entry) =>
        string.Equals(entry.DownloadUrl, "builtin:classic-acgn.json", StringComparison.Ordinal);

    private static PluginEntry? CreateBuiltinClassicWorkPack()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "packs", "classic-acgn.json");
        if (!File.Exists(path)) return null;

        return new PluginEntry(
            Id: "classic-acgn-pack",
            Name: "经典 ACGN 曲目识别包",
            Description: "收录 58 部经典动画/游戏与 230+ 首代表 OP/ED/插曲/OST，导入后自动识别曲目归属（增量合并，不覆盖已有设定）。",
            Author: "DimensionalRadio",
            Version: "1.0.0",
            Kind: "work",
            Homepage: string.Empty,
            DownloadUrl: "builtin:classic-acgn.json",
            License: "MIT",
            Recommended: true);
    }

    private static (bool Installed, bool UpdateAvailable) BuiltinWorkPackState(PluginEntry entry)
    {
        var record = WorkPackService.ReadInstalledPack(entry.Id);
        if (record is null) return (false, false);

        var updateAvailable = !string.Equals(record.Version, entry.Version, StringComparison.OrdinalIgnoreCase);
        return (true, updateAvailable);
    }

    private async Task ImportBuiltinWorkPackAsync(PluginItemVm item)
    {
        var task = _downloads.Begin($"导入「{item.Name}」");
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "packs", "classic-acgn.json");
            var result = await Task.Run(() =>
            {
                var imported = WorkPackService.ImportPack(_runtime.Library, path, _runtime.Settings.VideoDirectory);
                WorkPackService.SaveInstalledPack(item.Entry.Id, item.Entry.Version, imported.AddedWorkIds);
                return imported;
            });
            _ = _runtime.RefreshAsync();
            _downloads.Finish(task, "完成");

            var parts = new List<string>();
            if (result.WorksAdded > 0) parts.Add($"新增 {result.WorksAdded} 部作品");
            if (result.WorksMerged > 0) parts.Add($"合并 {result.WorksMerged} 部作品");
            if (result.TracksAdded > 0) parts.Add($"新增 {result.TracksAdded} 首歌");

            var summary = parts.Count > 0
                ? $"已合并进本地曲库：{string.Join("，", parts)}。"
                : "本地曲库已包含全部曲目，已记录安装状态。";

            ConfirmWindow.Alert(Application.Current.MainWindow, item.Name, summary);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"导入内置作品源失败：{item.Name}", exception);
            _downloads.Finish(task, "失败", failed: true);
            ConfirmWindow.Alert(Application.Current.MainWindow, $"「{item.Name}」导入失败", exception.Message);
        }
        finally
        {
            _busyPluginIds.Remove(item.Entry.Id);
            item.Installing = false;
            ApplyFilter();
        }
    }

    private async Task UninstallBuiltinWorkPackAsync(PluginItemVm item)
    {
        try
        {
            var confirmed = ConfirmWindow.Show(
                Application.Current.MainWindow,
                $"卸载「{item.Name}」",
                "将移除该曲库包导入的未配置壁纸的作品；你已自行配置壁纸的作品会自动保留。",
                "卸载");

            if (!confirmed) return;

            var result = await Task.Run(() => WorkPackService.UninstallPack(_runtime.Library, item.Entry.Id));
            _ = _runtime.RefreshAsync();

            var detail = result.KeptWorksWithWallpaper > 0
                ? $"已移除 {result.RemovedWorks} 部作品，保留 {result.KeptWorksWithWallpaper} 部已配置壁纸的作品。"
                : $"已移除 {result.RemovedWorks} 部作品。";
            ConfirmWindow.Alert(Application.Current.MainWindow, $"已卸载「{item.Name}」", detail);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"卸载内置作品源失败：{item.Name}", exception);
            ConfirmWindow.Alert(Application.Current.MainWindow, $"「{item.Name}」卸载失败", exception.Message);
        }
        finally
        {
            _busyPluginIds.Remove(item.Entry.Id);
            item.Installing = false;
            ApplyFilter();
        }
    }

    [RelayCommand]
    private async Task ReloadAsync() => await LoadPluginsAsync(_runtime.Settings.PluginMirror);

    [RelayCommand]
    private async Task ActAsync(PluginItemVm? item)
    {
        // 本地卡片没有装卸流程，按钮本来就藏着；再用 _busyPluginIds 按插件 ID 防重入，避免刷新卡片后反复点。
        if (item is null || item.Installing || item.IsLocal) return;
        if (!_busyPluginIds.Add(item.Entry.Id)) return;

        item.Installing = true;

        // 内置经典 ACGN 曲目识别包：已安装且无更新时执行安全卸载，否则增量安装/更新。
        if (IsBuiltinWorkPack(item.Entry))
        {
            if (item.Installed && !item.UpdateAvailable)
                await UninstallBuiltinWorkPackAsync(item);
            else
                await ImportBuiltinWorkPackAsync(item);
            return;
        }

        // 装着的、清单里没有更新的，点它就是卸。
        if (item.Installed && !item.UpdateAvailable)
        {
            try
            {
                // 运行时的 DLL 正被壁纸后端占着，先松开再删，不然只能等下次启动。
                if (item.Entry.Kind == "runtime") _runtime.ReleaseWallpaperBackend();

                var clean = _host.Uninstall(item.Entry);

                // 卸完再重建后端，它才知道 DLL 已经没了。
                if (item.Entry.Kind == "runtime") _runtime.RefreshWallpaperBackend();

                if (!clean)
                {
                    ConfirmWindow.Alert(Application.Current.MainWindow, $"「{item.Name}」卸载",
                        "卸载将在重启程序后生效。");
                }
            }
            finally
            {
                _busyPluginIds.Remove(item.Entry.Id);
                item.Installing = false;
                ApplyFilter();
            }

            return;
        }

        if (!item.Entry.CanDownload)
        {
            _busyPluginIds.Remove(item.Entry.Id);
            item.Installing = false;
            if (!string.IsNullOrWhiteSpace(item.Entry.Homepage)) Shell.OpenUrl(item.Entry.Homepage);
            return;
        }

        // 首次安装且插件声明了使用协议或隐私政策时，先请用户阅读并同意；未声明的插件不打扰。
        if (!item.Installed && item.Entry.HasLegalNotice && !ConfirmPluginLegalNotice(item.Entry))
        {
            _busyPluginIds.Remove(item.Entry.Id);
            item.Installing = false;
            return;
        }

        var task = _downloads.Begin($"{(item.UpdateAvailable ? "更新" : "安装")}「{item.Name}」");

        try
        {
            var progress = new Progress<double>(value => task.Progress = value);
            await _host.InstallAsync(item.Entry, progress);

            // 装的是 libmpv，直接接上壁纸后端，不用重启也不用再找地方点检测。
            if (item.Entry.Kind == "runtime") _runtime.RefreshWallpaperBackend();

            _downloads.Finish(task, "完成");
        }
        catch (PluginInstallException exception)
        {
            RadioLog.Warn($"插件安装失败：{item.Name} — {exception.Message}");
            _downloads.Finish(task, "失败", failed: true);
            ConfirmWindow.Alert(Application.Current.MainWindow, $"「{item.Name}」没有装成", exception.Message);
        }
        catch (UnauthorizedAccessException)
        {
            _downloads.Finish(task, "失败", failed: true);
            ConfirmWindow.Alert(Application.Current.MainWindow, $"「{item.Name}」没有卸掉",
                "删除失败，重启程序后再试。");
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"插件安装失败：{item.Name}", exception);
            _downloads.Finish(task, "失败", failed: true);
        }
        finally
        {
            _busyPluginIds.Remove(item.Entry.Id);
            item.Installing = false;
            ApplyFilter();
        }
    }

    private static bool ConfirmPluginLegalNotice(PluginEntry entry)
    {
        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.TermsOfUse))
            sections.Add($"## 使用协议\n\n{entry.TermsOfUse.Trim()}");
        if (!string.IsNullOrWhiteSpace(entry.PrivacyPolicy))
            sections.Add($"## 隐私政策\n\n{entry.PrivacyPolicy.Trim()}");

        var content = $"# 安装「{entry.Name}」前请阅读以下条款\n\n" + string.Join("\n\n---\n\n", sections);
        return TextContentWindow.ShowConsent(
            Application.Current.MainWindow,
            $"「{entry.Name}」使用协议与隐私政策",
            content,
            "同意并安装");
    }

    private async Task LoadPluginsAsync(PluginMirror mirror)
    {
        if (IsLoading) return;

        IsLoading = true;
        HasError = false;
        ShowPlaceholder = false;
        StatusText = "正在读取插件仓库…";

        try
        {
            var plugins = await new PluginCatalog(mirror).FetchAsync();

            // 清单里新出现的文件先登记进信任表；已经登记过的不会被覆盖，
            // 本地装的是什么以本地为准，升级由安装流程按真实文件重新登记。
            if (_host.Trust(plugins)) _host.Reload();

            Plugins = new ObservableCollection<PluginEntry>(plugins);
            ApplyFilter();

            if (Plugins.Count == 0)
            {
                HasPlugins = false;
                ShowPlaceholder = true;
                StatusText = "暂无插件";
            }
        }
        catch (PluginFeedException exception)
        {
            Plugins = [];
            Displayed = [];
            HasPlugins = false;
            ShowPlaceholder = true;
            HasError = true;
            StatusText = exception.Message;
            RadioLog.Warn($"读取插件仓库失败：{exception.Message}");
        }
        finally
        {
            IsLoading = false;
            ShowPlaceholder = !HasPlugins;
        }
    }
}
