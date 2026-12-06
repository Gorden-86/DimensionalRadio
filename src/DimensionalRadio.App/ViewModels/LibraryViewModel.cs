using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using Microsoft.Win32;

namespace DimensionalRadio.App.ViewModels;

/// <summary>场景编辑里的一首歌，带一个"是否关联到本场景"的勾。</summary>
public partial class TrackChoice(LibraryTrack track, bool isSelected) : ObservableObject
{
    public LibraryTrack Track { get; } = track;

    [ObservableProperty] private bool _isSelected = isSelected;
}

/// <summary>
/// 场景库：把原「作品库」和「场景管理」合一。
/// 左栏选作品（或合集），右栏直接切换管理该作品下的「场景」和「歌曲与作品信息」，不再两页来回跳。
/// </summary>
public partial class LibraryViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private IReadOnlyList<WorkSummary> _allWorks = [];

    public LibraryViewModel(RadioRuntime runtime, PluginHost host)
    {
        _runtime = runtime;
        _host = host;

        HasVideoSource = _host.VideoSources.Count > 0;
        host.Changed += () =>
        {
            HasVideoSource = _host.VideoSources.Count > 0;
            OnPropertyChanged(nameof(VideoSourceLabel));
        };
    }

    public IReadOnlyList<SceneResourceType> ResourceTypes { get; } = Enum.GetValues<SceneResourceType>();

    [ObservableProperty] private bool _hasVideoSource;

    public string VideoSourceLabel => _host.VideoSources.FirstOrDefault() is { } source
        ? $"从{source.Name.Replace("视频源", "")}加载"
        : "选择视频加载";

    // 右栏两个标签：场景（默认） / 歌曲与作品信息
    [ObservableProperty] private bool _showScenesTab = true;
    [ObservableProperty] private bool _showWorkTab;

    // 左栏：作品列表
    [ObservableProperty] private ObservableCollection<WorkSummary> _works = [];
    [ObservableProperty] private WorkSummary? _selectedWork;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _newWorkName = string.Empty;
    [ObservableProperty] private bool _hasWorkSelection;

    // 作品与歌曲编辑
    [ObservableProperty] private string _editWorkName = string.Empty;
    [ObservableProperty] private string _editWorkOriginal = string.Empty;
    [ObservableProperty] private string _editWorkAliases = string.Empty;
    [ObservableProperty] private ObservableCollection<LibraryTrack> _tracks = [];
    [ObservableProperty] private LibraryTrack? _selectedTrack;
    [ObservableProperty] private string _trackAliases = string.Empty;
    [ObservableProperty] private string _newTrackTitle = string.Empty;
    [ObservableProperty] private string _newTrackArtist = string.Empty;

    // 场景列表与编辑
    [ObservableProperty] private ObservableCollection<Scene> _scenes = [];
    [ObservableProperty] private Scene? _selectedScene;
    [ObservableProperty] private ObservableCollection<TrackChoice> _choices = [];
    [ObservableProperty] private string _newSceneName = string.Empty;
    [ObservableProperty] private string _editSceneName = string.Empty;
    [ObservableProperty] private string _editScenePath = string.Empty;
    [ObservableProperty] private SceneResourceType _editSceneType = SceneResourceType.Video;
    [ObservableProperty] private bool _editSceneEnabled = true;
    [ObservableProperty] private bool _editSceneDefault;
    [ObservableProperty] private bool _hasSceneSelection;
    [ObservableProperty] private bool _hasResource;

    // 统一状态反馈
    [ObservableProperty] private string _feedback = string.Empty;
    [ObservableProperty] private bool _hasFeedback;

    [RelayCommand]
    private void SwitchToScenes()
    {
        ShowScenesTab = true;
        ShowWorkTab = false;
    }

    [RelayCommand]
    private void SwitchToWork()
    {
        ShowScenesTab = false;
        ShowWorkTab = true;
    }

    // —— 作品与歌曲 ——

    [RelayCommand]
    private void CreateWork()
    {
        if (string.IsNullOrWhiteSpace(NewWorkName))
        {
            ShowFeedback("作品名不能为空");
            return;
        }

        var id = _runtime.Library.CreateWork(NewWorkName, string.Empty, []);
        NewWorkName = string.Empty;
        Refresh();
        FocusWork(id);
        ShowFeedback("作品已创建");
    }

    [RelayCommand]
    private void SaveWork()
    {
        if (SelectedWork is null) return;

        if (string.IsNullOrWhiteSpace(EditWorkName))
        {
            ShowFeedback("作品名不能为空");
            return;
        }

        var aliases = EditWorkAliases
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        _runtime.Library.UpdateWork(SelectedWork.Work.Id, EditWorkName, EditWorkOriginal, aliases);
        var id = SelectedWork.Work.Id;
        Refresh();
        FocusWork(id);
        ShowFeedback("作品已保存");
    }

    [RelayCommand]
    private void DeleteWork()
    {
        if (SelectedWork is null) return;

        if (!ConfirmWindow.Show(Application.Current.MainWindow, "删除作品",
            $"删除「{SelectedWork.Work.Name}」？它的场景和歌曲关联会一起删掉。", "删除"))
            return;

        _runtime.Library.DeleteWork(SelectedWork.Work.Id);
        SelectedWork = null;
        Refresh();
        ShowFeedback("作品已删除");
    }

    [RelayCommand]
    private void AddTrack()
    {
        if (SelectedWork is null)
        {
            ShowFeedback("先选一个作品");
            return;
        }

        if (string.IsNullOrWhiteSpace(NewTrackTitle))
        {
            ShowFeedback("歌曲名不能为空");
            return;
        }

        var track = _runtime.Library.AddTrack(NewTrackTitle, NewTrackArtist, string.Empty);
        _runtime.Library.LinkTrackToWork(track.Id, SelectedWork.Work.Id, 1.0, manual: true);

        NewTrackTitle = string.Empty;
        NewTrackArtist = string.Empty;

        var workId = SelectedWork.Work.Id;
        var sceneId = SelectedScene?.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(sceneId);
        ShowFeedback($"已添加「{track.Title}」");
    }

    [RelayCommand]
    private void RemoveTrack()
    {
        if (SelectedTrack is null || SelectedWork is null) return;

        _runtime.Library.UnlinkTrack(SelectedTrack.Id);
        var workId = SelectedWork.Work.Id;
        var sceneId = SelectedScene?.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(sceneId);
        ShowFeedback("已从作品移除");
    }

    [RelayCommand]
    private void SaveTrackAliases()
    {
        if (SelectedTrack is null) return;

        var aliases = TrackAliases
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        _runtime.Library.SetTrackAliases(SelectedTrack.Id, aliases);
        ShowFeedback("别名已保存");
    }

    // —— 场景 ——

    [RelayCommand]
    private void CreateScene()
    {
        if (SelectedWork is null)
        {
            ShowFeedback("先选一个作品");
            return;
        }

        var typed = NewSceneName.Trim();
        string name;
        if (typed.Length > 0)
        {
            if (Scenes.Any(s => string.Equals(s.Name.Trim(), typed, StringComparison.OrdinalIgnoreCase)))
            {
                ShowFeedback($"已存在名为「{typed}」的场景，请换一个名称");
                return;
            }
            name = typed;
        }
        else
        {
            name = NextAvailableSceneName();
        }
        var id = _runtime.Library.CreateScene(SelectedWork.Work.Id, name, string.Empty, SceneResourceType.Video, isDefault: Scenes.Count == 0);

        NewSceneName = string.Empty;
        var workId = SelectedWork.Work.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(id);
        SwitchToScenes();
        ShowFeedback("场景已创建");
    }

    [RelayCommand]
    private void SaveScene()
    {
        if (SelectedScene is null) return;

        var trimmedName = EditSceneName.Trim();
        if (trimmedName.Length == 0)
        {
            ShowFeedback("场景名不能为空");
            return;
        }

        if (Scenes.Any(s => s.Id != SelectedScene.Id &&
                            string.Equals(s.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowFeedback($"已存在名为「{trimmedName}」的场景，请换一个名称");
            return;
        }

        var updated = SelectedScene with
        {
            Name = trimmedName,
            ResourcePath = EditScenePath.Trim(),
            ResourceType = EditSceneType,
            IsEnabled = EditSceneEnabled,
            IsDefault = EditSceneDefault
        };

        _runtime.Library.UpdateScene(updated);
        _runtime.Library.SetSceneTracks(updated.Id, Choices.Where(choice => choice.IsSelected).Select(choice => choice.Track.Id).ToArray());

        ReloadScenes(updated.Id);
        ShowFeedback("场景已保存");
    }

    [RelayCommand]
    private void DeleteScene()
    {
        if (SelectedScene is null || SelectedWork is null) return;

        if (!ConfirmWindow.Show(Application.Current.MainWindow, "删除场景",
            $"删除场景「{SelectedScene.Name}」？", "删除"))
            return;

        _runtime.Library.DeleteScene(SelectedScene.Id);
        var workId = SelectedWork.Work.Id;
        SelectedScene = null;
        Refresh();
        FocusWork(workId);
        ReloadScenes(null);
        ShowFeedback("场景已删除");
    }

    [RelayCommand]
    private async Task ApplySceneAsync()
    {
        if (SelectedScene is null) return;

        var error = await _runtime.ApplySceneAsync(SelectedScene.Id);
        ShowFeedback(error ?? $"已切换到「{SelectedScene.Name}」");
    }

    [RelayCommand]
    private void BrowseResource()
    {
        if (EditSceneType == SceneResourceType.Video && !MpvLibrary.IsAvailable())
        {
            ShowFeedback("视频壁纸需要 libmpv，可在插件中心安装");
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择壁纸文件",
            Filter = EditSceneType switch
            {
                SceneResourceType.Web => "网页|*.html;*.htm|所有文件|*.*",
                SceneResourceType.Image => "图片 / GIF|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|所有文件|*.*",
                _ => "视频|*.mp4;*.webm;*.mkv;*.mov;*.avi|所有文件|*.*"
            }
        };

        if (dialog.ShowDialog() == true) EditScenePath = dialog.FileName;
    }

    public bool CanPreviewResource => !string.IsNullOrWhiteSpace(EditScenePath);

    [RelayCommand]
    private void PreviewResource()
    {
        var path = EditScenePath.Trim();
        if (path.Length == 0) return;

        if (EditSceneType == SceneResourceType.Video)
        {
            if (!File.Exists(path))
            {
                ShowFeedback("视频文件不存在，请检查路径");
                return;
            }
            if (!MpvLibrary.IsAvailable())
            {
                ShowFeedback("预览视频需要 libmpv，可在插件中心安装");
                return;
            }

            var preview = new VideoPreviewWindow(path, EditSceneName.Trim(), _runtime);
            if (Application.Current.MainWindow is { } owner) preview.Owner = owner;
            preview.ShowDialog();
            return;
        }

        if (File.Exists(path) || path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            Shell.OpenUrl(path);
        }
        else
        {
            ShowFeedback("资源路径不存在");
        }
    }

    private string NextAvailableSceneName()
    {
        const string baseName = "新场景";
        if (!Scenes.Any(s => string.Equals(s.Name.Trim(), baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!Scenes.Any(s => string.Equals(s.Name.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
    }

    [RelayCommand]
    private async Task OpenBiliPickerAsync()
    {
        var source = _host.VideoSources.FirstOrDefault();
        if (source is null)
        {
            ShowFeedback("未安装视频源插件");
            return;
        }

        if (!MpvLibrary.IsAvailable())
        {
            ShowFeedback("预览需要 libmpv，可在插件中心安装");
            return;
        }

        var initialQuery = SelectedWork?.Work.Name ?? string.Empty;
        var window = new BiliVideoPickerWindow(source, MpvLibrary.ResolvePath(), _runtime,
            initialQuery, _runtime.State.Playback.Title);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() == true && !string.IsNullOrEmpty(window.SelectedPath))
        {
            EditScenePath = window.SelectedPath;
            HasResource = true;
            ShowFeedback("视频已加载为壁纸");
        }
    }

    // —— 刷新与联动 ——

    public void Refresh()
    {
        var selectedWorkId = SelectedWork?.Work.Id;
        var selectedTrackId = SelectedTrack?.Id;
        var selectedSceneId = SelectedScene?.Id;

        _allWorks = _runtime.Library.GetWorkSummaries();
        ApplyFilter();

        if (selectedWorkId is not null) FocusWork(selectedWorkId.Value);
        else if (Works.Count > 0) SelectedWork = Works[0];

        if (selectedTrackId is not null)
            SelectedTrack = Tracks.FirstOrDefault(track => track.Id == selectedTrackId);

        ReloadScenes(selectedSceneId);
    }

    public void FocusWork(int workId, bool openScenes = false)
    {
        if (_allWorks.Count == 0) _allWorks = _runtime.Library.GetWorkSummaries();

        var summary = _allWorks.FirstOrDefault(item => item.Work.Id == workId);
        if (summary is null) return;

        if (!Works.Contains(summary))
        {
            SearchText = string.Empty;
            ApplyFilter();
        }

        SelectedWork = Works.FirstOrDefault(item => item.Work.Id == workId);
        if (openScenes) SwitchToScenes();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSelectedWorkChanged(WorkSummary? value)
    {
        HasWorkSelection = value is not null;
        Tracks = [];
        SelectedTrack = null;
        EditWorkName = value?.Work.Name ?? string.Empty;
        EditWorkOriginal = value?.Work.OriginalName ?? string.Empty;
        EditWorkAliases = value is null ? string.Empty : string.Join(Environment.NewLine, value.Work.Aliases);

        if (value is null)
        {
            Scenes = [];
            SelectedScene = null;
            return;
        }

        var work = _runtime.Library.GetWork(value.Work.Id);
        if (work is not null)
        {
            EditWorkAliases = string.Join(Environment.NewLine, work.Aliases);
            Tracks = new ObservableCollection<LibraryTrack>(_runtime.Library.GetTracksOfWork(work.Id));
        }

        ReloadScenes(null);
    }

    partial void OnSelectedTrackChanged(LibraryTrack? value)
    {
        TrackAliases = value is null
            ? string.Empty
            : string.Join(Environment.NewLine, _runtime.Library.GetTrackAliases(value.Id));
    }

    partial void OnSelectedSceneChanged(Scene? value)
    {
        HasSceneSelection = value is not null;
        if (value is null)
        {
            EditSceneName = string.Empty;
            EditScenePath = string.Empty;
            Choices = [];
            HasResource = false;
            return;
        }

        EditSceneName = value.Name;
        EditScenePath = value.ResourcePath;
        EditSceneType = value.ResourceType;
        EditSceneEnabled = value.IsEnabled;
        EditSceneDefault = value.IsDefault;
        HasResource = File.Exists(value.ResourcePath);

        var linked = _runtime.Library.GetSceneTracks(value.Id).Select(track => track.Id).ToHashSet();
        Choices = new ObservableCollection<TrackChoice>(
            _runtime.Library.GetTracksOfWork(value.WorkId)
                .Select(track => new TrackChoice(track, linked.Contains(track.Id))));
    }

    partial void OnEditScenePathChanged(string value)
    {
        HasResource = File.Exists(value);
        OnPropertyChanged(nameof(CanPreviewResource));
    }

    private void ReloadScenes(int? selectSceneId)
    {
        if (SelectedWork is null)
        {
            Scenes = [];
            SelectedScene = null;
            return;
        }

        Scenes = new ObservableCollection<Scene>(_runtime.Library.GetScenes(SelectedWork.Work.Id));

        if (selectSceneId is not null) SelectedScene = Scenes.FirstOrDefault(scene => scene.Id == selectSceneId);
        else if (SelectedScene is not null && !Scenes.Any(scene => scene.Id == SelectedScene.Id)) SelectedScene = null;

        if (SelectedScene is null && Scenes.Count > 0) SelectedScene = Scenes[0];
    }

    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? _allWorks
            : _allWorks.Where(item =>
                item.Work.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Work.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Work.Aliases.Any(alias => alias.Contains(query, StringComparison.OrdinalIgnoreCase)));

        Works = new ObservableCollection<WorkSummary>(filtered);
    }

    // —— 场景与作品分享（口令 / 离线完整包）及统一导入 ——

    [RelayCommand]
    private async Task OpenImportDialogAsync()
    {
        var window = new ImportWorkPackWindow();
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() != true) return;

        if (window.ParsedManifest is { } manifest)
        {
            try
            {
                var result = await Task.Run(() => WorkPackService.ImportManifest(_runtime.Library, manifest));
                Refresh();
                _ = _runtime.RefreshAsync();
                ShowImportSummary(result, manifest);
            }
            catch (Exception ex)
            {
                RadioLog.Warn("导入分享口令失败", ex);
                ShowFeedback($"导入失败：{ex.Message}");
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(window.SelectedFilePath))
            await ImportPackFileAsync(window.SelectedFilePath, Path.GetFileName(window.SelectedFilePath));
    }

    private async Task ImportPackFileAsync(string path, string label)
    {
        try
        {
            ShowFeedback($"正在导入 {label}…");
            var videoDir = _runtime.Settings.VideoDirectory;
            var result = await Task.Run(() => WorkPackService.ImportPack(_runtime.Library, path, videoDir));
            Refresh();
            _ = _runtime.RefreshAsync();
            ShowImportSummary(result, manifest: null);
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"导入作品包失败：{path}", ex);
            ShowFeedback($"导入失败：{ex.Message}");
        }
    }

    private void ShowImportSummary(WorkPackImportResult result, WorkPackManifest? manifest)
    {
        var parts = new List<string>();
        if (result.WorksAdded > 0) parts.Add($"新增 {result.WorksAdded} 部作品");
        if (result.WorksMerged > 0) parts.Add($"合并 {result.WorksMerged} 部");
        if (result.TracksAdded > 0) parts.Add($"新增 {result.TracksAdded} 首歌");
        if (result.ScenesAdded > 0) parts.Add($"新增 {result.ScenesAdded} 个场景");
        if (result.AssetsExtracted > 0) parts.Add($"落盘 {result.AssetsExtracted} 个素材");

        var bvRefs = manifest?.Works
            .SelectMany(w => w.Scenes)
            .Select(s => s.SourceRef)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct()
            .ToArray() ?? [];

        if (bvRefs.Length > 0)
            parts.Add($"含 B 站源 {string.Join("/", bvRefs)}");

        ShowFeedback(parts.Count > 0 ? $"导入完成：{string.Join("，", parts)}" : "已是最新，无需重复导入");
    }

    [RelayCommand]
    private void CopySceneShareCode()
    {
        if (SelectedScene is null) return;

        try
        {
            var code = WorkPackService.ExportSceneShareCode(_runtime.Library, SelectedScene.Id);
            Clipboard.SetText(code);
            ShowFeedback("已复制单场景分享口令");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("复制单场景口令失败", ex);
            ShowFeedback($"生成口令失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ExportSceneFullPackAsync()
    {
        if (SelectedScene is null) return;

        var sceneId = SelectedScene.Id;
        var safeName = SanitizeFileName($"{SelectedWork?.Work.Name ?? "scene"}-{SelectedScene.Name}");
        var dialog = new SaveFileDialog
        {
            Title = "导出单场景离线完整包（含本地壁纸素材）",
            Filter = "次元电台离线包 (*.drpack)|*.drpack",
            FileName = $"{safeName}{WorkPackService.FullExtension}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            ShowFeedback("正在打包单场景离线包…");
            var assetCount = await Task.Run(() => WorkPackService.ExportSceneFullPack(_runtime.Library, sceneId, dialog.FileName));
            ShowFeedback($"已导出场景包（含 {assetCount} 个本地素材）");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("导出单场景离线包失败", ex);
            ShowFeedback($"打包失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void CopyWorkShareCode()
    {
        if (SelectedWork is null) return;

        try
        {
            var code = WorkPackService.ExportWorkShareCode(_runtime.Library, SelectedWork.Work.Id);
            Clipboard.SetText(code);
            ShowFeedback("已复制整部作品分享口令");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("复制作品口令失败", ex);
            ShowFeedback($"生成口令失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ExportFullPackAsync()
    {
        if (SelectedWork is null) return;

        var workId = SelectedWork.Work.Id;
        var safeName = SanitizeFileName(SelectedWork.Work.Name);
        var dialog = new SaveFileDialog
        {
            Title = "导出整部作品离线完整包（含本地壁纸素材）",
            Filter = "次元电台离线包 (*.drpack)|*.drpack",
            FileName = $"{safeName}{WorkPackService.FullExtension}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            ShowFeedback("正在打包离线完整包…");
            var assetCount = await Task.Run(() => WorkPackService.ExportFullPack(_runtime.Library, workId, dialog.FileName));
            ShowFeedback($"已导出作品包（含 {assetCount} 个本地素材）");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("导出离线完整包失败", ex);
            ShowFeedback($"打包失败：{ex.Message}");
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "work" : cleaned;
    }

    private void ShowFeedback(string message)
    {
        Feedback = message;
        HasFeedback = true;
    }
}
