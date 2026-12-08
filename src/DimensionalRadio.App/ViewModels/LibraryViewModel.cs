using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using Microsoft.Win32;

namespace DimensionalRadio.App.ViewModels;

/// <summary>左栏作品条目：在 WorkSummary 基础上附带是否已配有效壁纸，方便置顶与筛选。</summary>
public sealed record WorkListItem(WorkSummary Summary, bool HasWallpaper)
{
    public Work Work => Summary.Work;
    public int TrackCount => Summary.TrackCount;
    public int SceneCount => Summary.SceneCount;
}

/// <summary>场景编辑里的一首歌，带一个"是否关联到本场景"的勾，勾选变化即时自动保存。</summary>
public partial class TrackChoice(LibraryTrack track, bool isSelected, Action? onChanged = null) : ObservableObject
{
    public LibraryTrack Track { get; } = track;

    [ObservableProperty] private bool _isSelected = isSelected;

    partial void OnIsSelectedChanged(bool value) => onChanged?.Invoke();
}

/// <summary>
/// 场景库：把原「作品库」和「场景管理」合一。
/// 左栏选作品（或合集），右栏直接切换管理该作品下的「场景」和「歌曲与作品信息」，不再两页来回跳。
/// </summary>
public partial class LibraryViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private readonly DispatcherTimer _nameSaveTimer;
    private readonly DispatcherTimer _workSaveTimer;
    private readonly DispatcherTimer _trackAliasSaveTimer;
    private IReadOnlyList<WorkListItem> _allWorks = [];
    private CancellationTokenSource? _previewCts;
    private string? _previewCacheKey;
    private bool _isLoadingScene;
    private bool _isLoadingWork;
    private bool _isLoadingTrack;

    public LibraryViewModel(RadioRuntime runtime, PluginHost host)
    {
        _runtime = runtime;
        _host = host;
        _runtime.StateChanged += OnRuntimeStateChanged;

        _nameSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _nameSaveTimer.Tick += (_, _) =>
        {
            _nameSaveTimer.Stop();
            if (!_isLoadingScene) TrySaveCurrentScene(showSavedToast: false);
        };

        _workSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _workSaveTimer.Tick += (_, _) =>
        {
            _workSaveTimer.Stop();
            if (!_isLoadingWork) SaveWorkQuietly();
        };

        _trackAliasSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _trackAliasSaveTimer.Tick += (_, _) =>
        {
            _trackAliasSaveTimer.Stop();
            if (!_isLoadingTrack) SaveTrackAliasesQuietly();
        };

        HasVideoSource = _host.VideoSources.Count > 0;
        host.Changed += () => HasVideoSource = _host.VideoSources.Count > 0;
    }


    [ObservableProperty] private bool _hasVideoSource;

    // 右栏两个标签：场景（默认） / 歌曲与作品信息
    [ObservableProperty] private bool _showScenesTab = true;
    [ObservableProperty] private bool _showWorkTab;

    // 左栏：作品列表（已配壁纸置顶，支持「全部 / 有壁纸」筛选）
    [ObservableProperty] private ObservableCollection<WorkListItem> _works = [];
    [ObservableProperty] private WorkListItem? _selectedWork;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _onlyWithWallpaper;
    [ObservableProperty] private string _newWorkName = string.Empty;
    [ObservableProperty] private bool _hasWorkSelection;

    [RelayCommand]
    private void ShowAllWorks() => OnlyWithWallpaper = false;

    [RelayCommand]
    private void ShowWallpaperWorks() => OnlyWithWallpaper = true;

    partial void OnOnlyWithWallpaperChanged(bool value) => ApplyFilter();

    // 作品与歌曲编辑
    [ObservableProperty] private string _editWorkName = string.Empty;
    [ObservableProperty] private string _editWorkOriginal = string.Empty;
    [ObservableProperty] private string _editWorkAliases = string.Empty;
    [ObservableProperty] private ObservableCollection<LibraryTrack> _tracks = [];
    [ObservableProperty] private LibraryTrack? _selectedTrack;
    [ObservableProperty] private bool _hasTrackSelection;
    [ObservableProperty] private string _trackAliases = string.Empty;
    [ObservableProperty] private string _newTrackTitle = string.Empty;
    [ObservableProperty] private string _newTrackArtist = string.Empty;

    // 场景列表与编辑
    [ObservableProperty] private ObservableCollection<Scene> _scenes = [];
    [ObservableProperty] private Scene? _selectedScene;
    [ObservableProperty] private ObservableCollection<TrackChoice> _choices = [];
    [ObservableProperty] private string _editSceneName = string.Empty;
    [ObservableProperty] private string _editScenePath = string.Empty;
    [ObservableProperty] private SceneResourceType _editSceneType = SceneResourceType.Video;
    [ObservableProperty] private bool _editSceneEnabled = true;
    [ObservableProperty] private bool _editSceneDefault;
    [ObservableProperty] private bool _hasSceneSelection;
    [ObservableProperty] private bool _hasResource;
    [ObservableProperty] private ImageSource? _scenePreview;
    [ObservableProperty] private bool _hasScenePreview;
    [ObservableProperty] private string _resourceDisplayName = "尚未选择画面";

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

    private void SaveWorkQuietly()
    {
        if (SelectedWork is null || string.IsNullOrWhiteSpace(EditWorkName)) return;

        var trimmedName = EditWorkName.Trim();
        var trimmedOriginal = EditWorkOriginal.Trim();
        var aliases = EditWorkAliases
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        var workId = SelectedWork.Work.Id;
        _runtime.Library.UpdateWork(workId, trimmedName, trimmedOriginal, aliases);

        // 原地更新当前条目名称，避免重建列表打断输入框光标。
        var updatedWork = SelectedWork.Work with { Name = trimmedName, OriginalName = trimmedOriginal, Aliases = aliases };
        var updatedItem = SelectedWork with { Summary = SelectedWork.Summary with { Work = updatedWork } };
        _allWorks = _allWorks.Select(w => w.Work.Id == workId ? updatedItem : w).ToArray();
        var idx = Works.IndexOf(SelectedWork);
        if (idx >= 0)
        {
            _isLoadingWork = true;
            try
            {
                Works[idx] = updatedItem;
                SelectedWork = updatedItem;
            }
            finally
            {
                _isLoadingWork = false;
            }
        }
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

    private void SaveTrackAliasesQuietly()
    {
        if (SelectedTrack is null) return;

        var aliases = TrackAliases
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        _runtime.Library.SetTrackAliases(SelectedTrack.Id, aliases);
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

        var name = NextAvailableSceneName();
        var id = _runtime.Library.CreateScene(SelectedWork.Work.Id, name, string.Empty, SceneResourceType.Video, isDefault: Scenes.Count == 0);

        var workId = SelectedWork.Work.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(id);
        SwitchToScenes();
        ShowFeedback("场景已创建");
    }

    [RelayCommand]
    private void SaveScene() => TrySaveCurrentScene(showSavedToast: true);

    private bool TrySaveCurrentScene(bool showSavedToast)
    {
        if (SelectedScene is null) return false;

        var trimmedName = EditSceneName.Trim();
        if (trimmedName.Length == 0)
        {
            ShowFeedback("场景名不能为空");
            return false;
        }

        if (Scenes.Any(s => s.Id != SelectedScene.Id &&
                            string.Equals(s.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowFeedback($"已存在名为「{trimmedName}」的场景，请换一个名称");
            return false;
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
        if (showSavedToast) ShowFeedback("场景已保存");
        return true;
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

    [ObservableProperty] private int? _previewingSceneId;

    public bool IsCurrentScenePreviewing => SelectedScene is not null && PreviewingSceneId == SelectedScene.Id;

    public string DesktopPreviewButtonText => IsCurrentScenePreviewing ? "退出预览" : "桌面预览";

    partial void OnPreviewingSceneIdChanged(int? value)
    {
        OnPropertyChanged(nameof(IsCurrentScenePreviewing));
        OnPropertyChanged(nameof(DesktopPreviewButtonText));
    }

    private void OnRuntimeStateChanged(object? sender, RadioState state)
    {
        if (PreviewingSceneId is int id && state.CurrentScene?.Id != id)
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (PreviewingSceneId == id && _runtime.State.CurrentScene?.Id != id)
                    PreviewingSceneId = null;
            });
        }
    }

    [RelayCommand]
    private async Task ApplySceneAsync()
    {
        if (SelectedScene is null) return;

        if (IsCurrentScenePreviewing)
        {
            await _runtime.ExitScenePreviewAsync();
            PreviewingSceneId = null;
            ShowFeedback("已退出桌面预览");
            return;
        }

        if (!TrySaveCurrentScene(showSavedToast: false)) return;

        var error = await _runtime.ApplySceneAsync(SelectedScene.Id);
        if (error is null)
        {
            PreviewingSceneId = SelectedScene.Id;
            ShowFeedback($"正在桌面预览「{SelectedScene.Name}」");
        }
        else
        {
            ShowFeedback(error);
        }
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

        if (dialog.ShowDialog() == true)
        {
            EditScenePath = dialog.FileName;
            var ext = Path.GetExtension(dialog.FileName).ToLowerInvariant();
            EditSceneType = ext switch
            {
                ".html" or ".htm" => SceneResourceType.Web,
                ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" => SceneResourceType.Image,
                _ => SceneResourceType.Video
            };
            if (TrySaveCurrentScene(showSavedToast: false))
            {
                RefreshCurrentWorkWallpaperFlag();
                if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                ShowFeedback("已绑定本地画面并保存");
            }
        }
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
            EditSceneType = SceneResourceType.Video;
            HasResource = true;
            if (TrySaveCurrentScene(showSavedToast: false))
            {
                RefreshCurrentWorkWallpaperFlag();
                if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                ShowFeedback("已绑定并保存为当前场景壁纸");
            }
        }
    }

    // —— 刷新与联动 ——

    public void Refresh()
    {
        var selectedWorkId = SelectedWork?.Work.Id;
        var selectedTrackId = SelectedTrack?.Id;
        var selectedSceneId = SelectedScene?.Id;

        _allWorks = BuildWorkListItems();
        ApplyFilter();

        if (selectedWorkId is not null) FocusWork(selectedWorkId.Value);
        else if (Works.Count > 0) SelectedWork = Works[0];

        if (selectedTrackId is not null)
            SelectedTrack = Tracks.FirstOrDefault(track => track.Id == selectedTrackId);

        ReloadScenes(selectedSceneId);
    }

    public void FocusWork(int workId, bool openScenes = false)
    {
        if (_allWorks.Count == 0) _allWorks = BuildWorkListItems();

        var item = _allWorks.FirstOrDefault(entry => entry.Work.Id == workId);
        if (item is null) return;

        if (!Works.Contains(item))
        {
            SearchText = string.Empty;
            OnlyWithWallpaper = false;
            ApplyFilter();
        }

        SelectedWork = Works.FirstOrDefault(entry => entry.Work.Id == workId);
        if (openScenes) SwitchToScenes();
    }

    private IReadOnlyList<WorkListItem> BuildWorkListItems()
    {
        var summaries = _runtime.Library.GetWorkSummaries();
        var items = new List<WorkListItem>(summaries.Count);
        foreach (var summary in summaries)
        {
            var hasWallpaper = summary.SceneCount > 0 && _runtime.Library
                .GetScenes(summary.Work.Id)
                .Any(s => !string.IsNullOrWhiteSpace(s.ResourcePath) && File.Exists(s.ResourcePath));
            items.Add(new WorkListItem(summary, hasWallpaper));
        }

        return items;
    }

    private void RefreshCurrentWorkWallpaperFlag()
    {
        if (SelectedWork is null) return;
        var workId = SelectedWork.Work.Id;
        var selectedSceneId = SelectedScene?.Id;
        _allWorks = BuildWorkListItems();
        ApplyFilter();
        SelectedWork = Works.FirstOrDefault(w => w.Work.Id == workId) ?? Works.FirstOrDefault();
        if (selectedSceneId is not null)
            SelectedScene = Scenes.FirstOrDefault(s => s.Id == selectedSceneId);
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSelectedWorkChanged(WorkListItem? value)
    {
        if (_isLoadingWork) return;
        _workSaveTimer.Stop();
        _isLoadingWork = true;
        try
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
        finally
        {
            _isLoadingWork = false;
        }
    }

    partial void OnEditWorkNameChanged(string value) => ScheduleWorkAutoSave();
    partial void OnEditWorkOriginalChanged(string value) => ScheduleWorkAutoSave();
    partial void OnEditWorkAliasesChanged(string value) => ScheduleWorkAutoSave();

    private void ScheduleWorkAutoSave()
    {
        if (_isLoadingWork || SelectedWork is null) return;
        _workSaveTimer.Stop();
        _workSaveTimer.Start();
    }

    partial void OnSelectedTrackChanged(LibraryTrack? value)
    {
        _trackAliasSaveTimer.Stop();
        _isLoadingTrack = true;
        try
        {
            HasTrackSelection = value is not null;
            TrackAliases = value is null
                ? string.Empty
                : string.Join(Environment.NewLine, _runtime.Library.GetTrackAliases(value.Id));
        }
        finally
        {
            _isLoadingTrack = false;
        }
    }

    partial void OnTrackAliasesChanged(string value)
    {
        if (_isLoadingTrack || SelectedTrack is null) return;
        _trackAliasSaveTimer.Stop();
        _trackAliasSaveTimer.Start();
    }

    partial void OnSelectedSceneChanged(Scene? value)
    {
        _nameSaveTimer.Stop();
        _isLoadingScene = true;
        try
        {
            HasSceneSelection = value is not null;
            if (value is null)
            {
                EditSceneName = string.Empty;
                EditScenePath = string.Empty;
                Choices = [];
                HasResource = false;
                ResourceDisplayName = "尚未选择画面";
                ClearScenePreview();
                return;
            }

            EditSceneName = value.Name;
            EditScenePath = value.ResourcePath;
            EditSceneType = value.ResourceType;
            EditSceneEnabled = value.IsEnabled;
            EditSceneDefault = value.IsDefault;
            HasResource = File.Exists(value.ResourcePath);
            ResourceDisplayName = ResolveResourceLabel(value.ResourcePath);

            var linked = _runtime.Library.GetSceneTracks(value.Id).Select(track => track.Id).ToHashSet();
            Choices = new ObservableCollection<TrackChoice>(
                _runtime.Library.GetTracksOfWork(value.WorkId)
                    .Select(track => new TrackChoice(track, linked.Contains(track.Id), OnSceneFieldChanged)));

            LoadScenePreview(value, forceRefreshThumb: false);
            OnPropertyChanged(nameof(IsCurrentScenePreviewing));
            OnPropertyChanged(nameof(DesktopPreviewButtonText));
        }
        finally
        {
            _isLoadingScene = false;
        }
    }

    partial void OnEditSceneNameChanged(string value)
    {
        if (_isLoadingScene) return;
        _nameSaveTimer.Stop();
        _nameSaveTimer.Start();
    }

    partial void OnEditSceneTypeChanged(SceneResourceType value) => OnSceneFieldChanged();
    partial void OnEditSceneEnabledChanged(bool value) => OnSceneFieldChanged();
    partial void OnEditSceneDefaultChanged(bool value) => OnSceneFieldChanged();

    private void OnSceneFieldChanged()
    {
        if (_isLoadingScene || SelectedScene is null) return;
        TrySaveCurrentScene(showSavedToast: false);
    }

    partial void OnEditScenePathChanged(string value)
    {
        HasResource = File.Exists(value);
        ResourceDisplayName = ResolveResourceLabel(value);
        OnPropertyChanged(nameof(CanPreviewResource));
    }

    private static string ResolveResourceLabel(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "尚未选择画面";
        var trimmed = path.Trim();
        var name = Path.GetFileNameWithoutExtension(trimmed);
        if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(trimmed);
        return File.Exists(trimmed) ? name : $"{name}（文件不存在）";
    }

    private void ClearScenePreview()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _previewCacheKey = null;
        ScenePreview = null;
        HasScenePreview = false;
    }

    /// <summary>异步加载当前场景的 16:9 缩略图预览（复用 thumbs 缓存与 ShellVideoInfo 抓帧）。</summary>
    private void LoadScenePreview(Scene scene, bool forceRefreshThumb)
    {
        var path = scene.ResourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ClearScenePreview();
            return;
        }

        var cacheKey = $"{scene.Id}|{path}";
        if (!forceRefreshThumb && HasScenePreview && string.Equals(_previewCacheKey, cacheKey, StringComparison.Ordinal))
            return;

        ClearScenePreview();
        _previewCacheKey = cacheKey;

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var token = cts.Token;

        _ = Task.Run(() =>
        {
            try
            {
                ImageSource? image = null;
                if (scene.ResourceType == SceneResourceType.Image)
                {
                    image = LoadBitmapImage(path, 480);
                }
                else if (scene.ResourceType == SceneResourceType.Video)
                {
                    var thumbPath = Path.Combine(AppPaths.ThumbnailDirectory, $"scene-{scene.Id}.jpg");
                    if (!forceRefreshThumb && File.Exists(thumbPath)
                        && File.GetLastWriteTimeUtc(thumbPath) >= File.GetLastWriteTimeUtc(path))
                    {
                        image = LoadBitmapImage(thumbPath, 480);
                    }

                    if (image is null)
                    {
                        image = ShellVideoInfo.TryGetThumbnail(path, 480, 270);
                        if (image is not null) SaveThumbnailCache(image, thumbPath);
                    }
                }

                if (token.IsCancellationRequested || image is null) return;
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    ScenePreview = image;
                    HasScenePreview = true;
                });
            }
            catch
            {
                // 缩略图失败保持占位即可，不影响编辑。
            }
        }, token);
    }

    private static BitmapImage? LoadBitmapImage(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveThumbnailCache(ImageSource source, string thumbPath)
    {
        try
        {
            if (source is not BitmapSource bmp) return;
            Directory.CreateDirectory(AppPaths.ThumbnailDirectory);
            var encoder = new JpegBitmapEncoder { QualityLevel = 86 };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var stream = File.Create(thumbPath);
            encoder.Save(stream);
        }
        catch
        {
        }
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
        IEnumerable<WorkListItem> filtered = _allWorks;

        if (OnlyWithWallpaper)
            filtered = filtered.Where(item => item.HasWallpaper);

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(item =>
                item.Work.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Work.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Work.Aliases.Any(alias => alias.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        // 有壁纸的作品始终排在前面，常用作品不会被大曲库淹没。
        Works = new ObservableCollection<WorkListItem>(
            filtered.OrderByDescending(item => item.HasWallpaper));
    }

    // —— 场景与作品分享（口令 / 离线完整包）及统一导入 ——

    [RelayCommand]
    private Task OpenImportDialogAsync() => RunImportDialogAsync(detectedShareCode: null);

    /// <summary>剪贴板自动识别到 DR1 口令时，直接弹出精简确认窗。</summary>
    public Task OpenDetectedShareCodeAsync(string shareCode) => RunImportDialogAsync(shareCode);

    /// <summary>主窗口拖入 .drpack 或 .json 文件时，先弹出预览确认窗再决定是否导入。</summary>
    public async Task ImportDroppedPackFileAsync(string path)
    {
        var window = new ImportWorkPackWindow(detectedPackFilePath: path);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() != true || string.IsNullOrWhiteSpace(window.SelectedFilePath)) return;
        await ImportPackFileAsync(window.SelectedFilePath, Path.GetFileName(window.SelectedFilePath), window.OverwriteConflicts);
    }

    /// <summary>在场景库页拖入视频/图片/网页文件时，直接绑定到当前选中场景或为当前作品新建场景。</summary>
    public void AssignDroppedMedia(string path, SceneResourceType type)
    {
        if (SelectedWork is null) return;

        // 切回「场景」子页让用户立刻看到预览卡变化。
        ShowScenesTab = true;

        if (SelectedScene is not null)
        {
            EditScenePath = path;
            EditSceneType = type;
            HasResource = true;
            if (TrySaveCurrentScene(showSavedToast: false))
            {
                RefreshCurrentWorkWallpaperFlag();
                if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                ShowFeedback($"已设为场景「{SelectedScene?.Name}」素材");
            }
            return;
        }

        var sceneName = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(sceneName)) sceneName = "新场景";
        var isDefault = Scenes.Count == 0;
        var newId = _runtime.Library.CreateScene(SelectedWork.Work.Id, sceneName, path, type, isDefault);
        ReloadScenes(newId);
        RefreshCurrentWorkWallpaperFlag();
        ShowFeedback($"已为「{SelectedWork.Work.Name}」新建场景「{sceneName}」");
    }

    private async Task RunImportDialogAsync(string? detectedShareCode)
    {
        var window = new ImportWorkPackWindow(detectedShareCode);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() != true) return;

        if (window.ParsedManifest is { } manifest)
        {
            try
            {
                var overwrite = window.OverwriteConflicts;
                var result = await Task.Run(() => WorkPackService.ImportManifest(_runtime.Library, manifest, overwrite));
                Refresh();
                _ = _runtime.RefreshAsync();
                ShowImportSummary(result);

                if (result.PendingDownloads is { Count: > 0 } pending)
                    _ = DownloadPendingScenesAsync(pending);
            }
            catch (Exception ex)
            {
                RadioLog.Warn("导入分享口令失败", ex);
                ShowFeedback($"导入失败：{ex.Message}");
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(window.SelectedFilePath))
            await ImportPackFileAsync(window.SelectedFilePath, Path.GetFileName(window.SelectedFilePath), window.OverwriteConflicts);
    }

    private async Task ImportPackFileAsync(string path, string label, bool overwriteConflicts = false)
    {
        try
        {
            ShowFeedback($"正在导入 {label}…");
            var videoDir = _runtime.Settings.VideoDirectory;
            var result = await Task.Run(() => WorkPackService.ImportPack(_runtime.Library, path, videoDir, overwriteConflicts));
            Refresh();
            if (SelectedScene is not null)
                LoadScenePreview(SelectedScene, forceRefreshThumb: true);
            _ = _runtime.RefreshAsync();
            ShowImportSummary(result);

            if (result.PendingDownloads is { Count: > 0 } pending)
                _ = DownloadPendingScenesAsync(pending);
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"导入作品包失败：{path}", ex);
            ShowFeedback($"导入失败：{ex.Message}");
        }
    }

    /// <summary>口令或轻量包导入后，自动通过已安装的视频源插件下载对应视频并回填到场景。</summary>
    private async Task DownloadPendingScenesAsync(IReadOnlyList<PendingSceneDownload> pending)
    {
        var plugins = _host.Loaded.OfType<IVideoPanelPlugin>().ToArray();
        var videoDir = _runtime.Settings.VideoDirectory;
        Directory.CreateDirectory(videoDir);

        var downloadedCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var succeeded = 0;
        var failed = 0;
        var noPluginCount = 0;

        for (var i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            try
            {
                // 1. 本轮已下载或本地视频目录已存在同视频源编号的文件，直接复用无需重下。
                if (!downloadedCache.TryGetValue(item.SourceRef, out var localPath))
                {
                    localPath = FindExistingVideoByRef(videoDir, item.SourceRef);
                }

                if (string.IsNullOrWhiteSpace(localPath))
                {
                    if (plugins.Length == 0)
                    {
                        noPluginCount++;
                        continue;
                    }

                    ShowFeedback($"正在下载视频（{i + 1}/{pending.Count}）：{item.SceneName}…");
                    localPath = await TryDownloadByRefAsync(plugins, item.SourceRef, videoDir);
                }

                if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                {
                    failed++;
                    continue;
                }

                downloadedCache[item.SourceRef] = localPath;

                var scene = _runtime.Library.GetScene(item.SceneId);
                if (scene is not null && string.IsNullOrWhiteSpace(scene.ResourcePath))
                {
                    _runtime.Library.UpdateScene(scene with { ResourcePath = localPath, ResourceType = SceneResourceType.Video });
                }

                if (item.OffsetSeconds is { } offsetSec)
                {
                    _runtime.Library.SaveWallpaperOffset(new WallpaperOffset(
                        item.SourceRef, item.SourceRef, localPath, offsetSec, DateTimeOffset.Now));
                }

                succeeded++;
                Refresh();
                _ = _runtime.RefreshAsync();
            }
            catch (Exception ex)
            {
                failed++;
                RadioLog.Warn($"[口令导入] 自动下载视频失败（{item.SourceRef} / {item.SceneName}）", ex);
            }
        }

        if (noPluginCount > 0 && succeeded == 0)
            ShowFeedback($"已导入场景，安装视频源插件后可自动下载视频（待下载 {noPluginCount} 个）");
        else if (failed == 0 && succeeded > 0)
            ShowFeedback($"场景视频已就绪（共 {succeeded} 个）");
        else if (succeeded > 0 || failed > 0)
            ShowFeedback($"视频下载完成：成功 {succeeded} 个，失败 {failed} 个");
    }

    private static string? FindExistingVideoByRef(string videoDir, string sourceRef)
    {
        if (!Directory.Exists(videoDir)) return null;
        try
        {
            return Directory.EnumerateFiles(videoDir, $"{sourceRef}*")
                .FirstOrDefault(path =>
                {
                    var ext = Path.GetExtension(path);
                    return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);
                });
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryDownloadByRefAsync(
        IVideoPanelPlugin[] plugins,
        string sourceRef,
        string targetDirectory)
    {
        foreach (var plugin in plugins)
        {
            try
            {
                var results = await plugin.SearchAsync(sourceRef);
                var matched = results.FirstOrDefault(v =>
                    string.Equals(v.Id, sourceRef, StringComparison.OrdinalIgnoreCase));
                if (matched is null) continue;

                var parts = await plugin.GetPartsAsync(matched);
                if (parts.Count == 0) continue;

                var downloaded = await plugin.DownloadPartAsync(matched, parts[0], targetDirectory);
                if (!string.IsNullOrWhiteSpace(downloaded.Path) && File.Exists(downloaded.Path))
                    return downloaded.Path;
            }
            catch (Exception ex)
            {
                RadioLog.Warn($"[口令导入] 通过插件 {plugin.Name} 下载 {sourceRef} 失败", ex);
            }
        }
        return null;
    }

    private void ShowImportSummary(WorkPackImportResult result)
    {
        var parts = new List<string>();
        if (result.WorksAdded > 0) parts.Add($"新增 {result.WorksAdded} 部作品");
        if (result.WorksMerged > 0) parts.Add($"合并 {result.WorksMerged} 部");
        if (result.TracksAdded > 0) parts.Add($"新增 {result.TracksAdded} 首歌");
        if (result.ScenesAdded > 0) parts.Add($"新增 {result.ScenesAdded} 个场景");
        if (result.ScenesOverwritten > 0) parts.Add($"覆盖 {result.ScenesOverwritten} 个场景");
        if (result.AssetsExtracted > 0) parts.Add($"落盘 {result.AssetsExtracted} 个素材");

        if (parts.Count > 0)
            ShowFeedback($"导入完成：{string.Join("，", parts)}");
        else if (result.PendingDownloads is not { Count: > 0 })
            ShowFeedback("已是最新，无需重复导入");
    }

    [RelayCommand]
    private void CopySceneShareCode()
    {
        if (SelectedScene is null) return;

        try
        {
            var code = WorkPackService.ExportSceneShareCode(_runtime.Library, SelectedScene.Id);
            Clipboard.SetText(code);
            MainWindow.MarkSelfCopiedShareCode(code);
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
        if (!TryPromptPackMeta(out var author, out var version)) return;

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
            var assetCount = await Task.Run(() => WorkPackService.ExportSceneFullPack(_runtime.Library, sceneId, dialog.FileName, author, version));
            ShowFeedback($"已导出场景包（含 {assetCount} 个本地素材）");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("导出单场景离线包失败", ex);
            ShowFeedback($"打包失败：{ex.Message}");
        }
    }

    private bool TryPromptPackMeta(out string author, out string version)
    {
        var initial = _runtime.Settings.PackAuthor;
        if (!ConfirmWindow.TryPromptPackMeta(
            Application.Current.MainWindow,
            initial,
            "1.0",
            out author,
            out version))
        {
            return false;
        }

        if (!string.Equals(author, initial, StringComparison.Ordinal))
        {
            var updated = _runtime.Settings.Clone();
            updated.PackAuthor = author;
            _runtime.UpdateSettings(updated);
        }

        return true;
    }

    [RelayCommand]
    private void CopyWorkShareCode()
    {
        if (SelectedWork is null) return;

        try
        {
            var code = WorkPackService.ExportWorkShareCode(_runtime.Library, SelectedWork.Work.Id);
            Clipboard.SetText(code);
            MainWindow.MarkSelfCopiedShareCode(code);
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
        if (!TryPromptPackMeta(out var author, out var version)) return;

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
            var assetCount = await Task.Run(() => WorkPackService.ExportFullPack(_runtime.Library, workId, dialog.FileName, author, version));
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

    private static void ShowFeedback(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Application.Current?.Dispatcher.InvokeAsync(() =>
            (Application.Current.MainWindow as MainWindow)?.ShowToast(message));
    }
}
