using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;

namespace DimensionalRadio.App.ViewModels;

/// <summary>
/// 首页：现在桌面上是什么场景、在放什么歌、认出了哪个作品、最近听过什么。
/// 场景预览只是预览，不是真正的桌面渲染，两者不混为一谈。
/// </summary>
public partial class DashboardViewModel : ObservableObject
{
    private readonly RadioRuntime _runtime;
    private int? _lastTrackId;

    public DashboardViewModel(RadioRuntime runtime) => _runtime = runtime;

    public event EventHandler? SceneManagerRequested;
    public event EventHandler? LibraryRequested;

    [ObservableProperty] private string _sceneName = "桌面上还没有次元场景";
    [ObservableProperty] private string _sceneWork = string.Empty;
    [ObservableProperty] private string _sceneBackend = string.Empty;
    [ObservableProperty] private string _sceneHint = "播放一首已识别的歌，这里会自动切换";
    [ObservableProperty] private ImageSource? _scenePreview;
    [ObservableProperty] private bool _hasScenePreview;

    [ObservableProperty] private string _trackTitle = "没有正在播放的音乐";
    [ObservableProperty] private string _trackArtist = "次元电台会监听系统里的播放器";
    [ObservableProperty] private string _trackMeta = string.Empty;
    [ObservableProperty] private string _playbackText = "无媒体";
    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private bool _hasCover;

    [ObservableProperty] private string _workName = "还没有识别到作品";
    [ObservableProperty] private string _matchText = "未识别";
    [ObservableProperty] private string _confidenceText = string.Empty;
    [ObservableProperty] private string _contextArtist = string.Empty;

    [ObservableProperty] private ObservableCollection<PlayHistoryEntry> _recentPlays = [];
    [ObservableProperty] private bool _hasRecent;
    [ObservableProperty] private bool _noRecent = true;

    [RelayCommand]
    private void OpenScenes() => SceneManagerRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenLibrary() => LibraryRequested?.Invoke(this, EventArgs.Empty);

    public void ApplyState(RadioState state)
    {
        var playback = state.Playback;
        var scene = state.CurrentScene;

        SceneName = scene?.Name ?? "桌面上还没有次元场景";
        SceneWork = scene is null ? string.Empty : scene.WorkName;
        SceneBackend = _runtime.Wallpaper.IsAvailable ? _runtime.Wallpaper.ProviderName : "壁纸后端未就绪";
        SceneHint = BuildSceneHint(state);
        UpdatePreview(scene);

        TrackTitle = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "没有正在播放的音乐";
        TrackArtist = playback.HasSession
            ? string.IsNullOrWhiteSpace(playback.Artist) ? "未知歌手" : playback.Artist
            : "正在等待播放器";
        TrackMeta = string.Join(" · ", new[] { playback.Album, playback.SourceName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        PlaybackText = !playback.HasSession ? "无媒体" : playback.IsPlaying ? "播放中" : "已暂停";

        Cover = ArtworkImage.Create(playback.Artwork);
        HasCover = Cover is not null;

        WorkName = state.Match.Work?.Name ?? "还没有识别到作品";
        MatchText = state.Match.Kind switch
        {
            MatchKind.Manual => "手动关联",
            MatchKind.Exact => "曲库命中",
            MatchKind.Alias => "别名命中",
            _ => "未识别"
        };
        ConfidenceText = state.Match.Matched ? $"{state.Match.Confidence:P0}" : string.Empty;
        ContextArtist = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Artist)
            ? $"演唱者：{playback.Artist}"
            : string.Empty;

        if (_lastTrackId != state.TrackId)
        {
            _lastTrackId = state.TrackId;
            ReloadRecent();
        }
    }

    private static string BuildSceneHint(RadioState state)
    {
        if (!string.IsNullOrWhiteSpace(state.WallpaperError)) return state.WallpaperError;
        if (state.CurrentScene is null) return state.DecisionReason;
        if (string.IsNullOrWhiteSpace(state.CurrentScene.ResourcePath)) return "场景没有壁纸文件";

        return state.DecisionReason;
    }

    private int _previewToken;

    private void UpdatePreview(Scene? scene)
    {
        _previewToken++;
        var token = _previewToken;

        ScenePreview = null;
        HasScenePreview = false;

        var resourcePath = scene?.ResourcePath;
        if (scene is null || string.IsNullOrWhiteSpace(resourcePath)) return;

        // 图片直接读；视频让它趁正在桌面播的时候抓一帧，存下来以后一直复用。
        if (scene.ResourceType == SceneResourceType.Image)
        {
            LoadPreview(resourcePath, token);
            return;
        }

        if (scene.ResourceType != SceneResourceType.Video) return;

        var thumbPath = Path.Combine(AppPaths.ThumbnailDirectory, $"scene-{scene.Id}.jpg");
        if (File.Exists(thumbPath))
        {
            LoadPreview(thumbPath, token);
            return;
        }

        // 用 Windows 资源管理器原生接口提取高清视频缩略图（不依赖 libmpv 正在播放），并写入缓存。
        var thread = new Thread(() =>
        {
            var thumb = ShellVideoInfo.TryGetThumbnail(resourcePath, 640, 360);
            if (thumb is null) return;

            SaveThumbnailCache(thumb, thumbPath);
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (token != _previewToken) return;
                ScenePreview = thumb;
                HasScenePreview = true;
            });
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void SaveThumbnailCache(ImageSource source, string thumbPath)
    {
        if (source is not BitmapSource bitmap) return;
        try
        {
            Directory.CreateDirectory(AppPaths.ThumbnailDirectory);
            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(thumbPath);
            encoder.Save(stream);
        }
        catch
        {
            // 缓存落盘失败不影响本次直接显示。
        }
    }

    private void LoadPreview(string path, int token)
    {
        // 截图是异步的，回来时可能已经切到别的场景了。
        if (token != _previewToken || !File.Exists(path)) return;

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();

            ScenePreview = image;
            HasScenePreview = true;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"场景预览图加载失败：{path}", exception);
        }
    }

    private void ReloadRecent()
    {
        var plays = _runtime.Library.GetRecentPlays();
        RecentPlays = new ObservableCollection<PlayHistoryEntry>(plays);
        HasRecent = plays.Count > 0;
        NoRecent = !HasRecent;
    }
}
