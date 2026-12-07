using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using Microsoft.Win32;

namespace DimensionalRadio.App.ViewModels;

/// <summary>
/// 正在播放：当前曲目的完整信息，外加手动纠正识别结果的入口。
/// 关联错了比没识别更难受，所以这一页必须能改。
/// </summary>
public partial class NowPlayingViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private readonly LyricsBoard _lyricsBoard;
    private byte[]? _lastArtworkBytes;
    private string _lastTrackKey = string.Empty;
    private int? _lastMatchedWorkId;

    /// <summary>只在程序集里创建，LyricsBoard 是 internal 的，构造也跟着 internal。</summary>
    internal NowPlayingViewModel(RadioRuntime runtime, PlaybackProgress progress, PluginHost host, LyricsBoard lyricsBoard)
    {
        _runtime = runtime;
        _host = host;
        _lyricsBoard = lyricsBoard;
        Progress = progress;
        _lyricsBoard.Updated += OnLyricFrameUpdated;
    }

    /// <summary>切入/切出正在播放页时开关歌词板订阅需求。</summary>
    public void SetActive(bool active) => _lyricsBoard.SetPageWants(active);

    /// <summary>读取当前音频频谱能量（复用宿主共享 WASAPI+FFT 引擎）。</summary>
    internal bool ReadAudioSpectrum(Span<float> destination) => _host.ReadAudioSpectrum(destination);

    /// <summary>正在播放页底部频谱是否跟随当前歌曲封面主色。</summary>
    internal bool SpectrumFollowsCover => _runtime.Settings.NowPlayingSpectrumFollowCover;

    /// <summary>提取当前封面主强调色，供页面底部的沉浸式面积频谱跟随配色。</summary>
    internal Color? GetCoverAccentColor()
    {
        var hex = CoverAccentExtractor.ExtractHex(_runtime.State.Playback.Artwork);
        if (string.IsNullOrWhiteSpace(hex)) return null;

        try
        {
            return ColorConverter.ConvertFromString(hex) is Color color ? color : null;
        }
        catch
        {
            return null;
        }
    }

    private void OnLyricFrameUpdated(LyricFrame frame)
    {
        // 没有安装任何歌词插件时，正在播放页静默不显示歌词区，不弹提示文案。
        var hasLyricsPlugin = _host.LyricsPlugins.Count > 0;
        var line1 = hasLyricsPlugin && frame.Playing ? frame.Text : string.Empty;
        var line2 = hasLyricsPlugin && frame.Playing
            ? (!string.IsNullOrWhiteSpace(frame.Translation) ? frame.Translation : frame.Romanization ?? string.Empty)
            : string.Empty;

        if (LyricLine1 != line1)
        {
            LyricLine1 = line1;
            HasLyricLine = !string.IsNullOrWhiteSpace(line1);
        }

        if (LyricLine2 != line2)
        {
            LyricLine2 = line2;
            HasLyricLine2 = !string.IsNullOrWhiteSpace(line2);
        }
    }

    /// <summary>和底部条共用同一个进度对象，两处显示不会打架。</summary>
    public PlaybackProgress Progress { get; }

    public event EventHandler<int>? LibraryRequested;
    public event EventHandler<string>? OpenLyricsSettingsRequested;
    public event EventHandler? InstallOnlineLyricsRequested;

    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private bool _hasCover;

    [ObservableProperty] private string _title = "没有正在播放的音乐";
    [ObservableProperty] private string _artist = string.Empty;
    [ObservableProperty] private string _album = string.Empty;
    [ObservableProperty] private string _sourceName = string.Empty;
    [ObservableProperty] private string _playbackText = "无媒体";
    [ObservableProperty] private bool _hasSession;
    [ObservableProperty] private bool _isPlaying;

    [ObservableProperty] private string _workName = "未识别";
    [ObservableProperty] private bool _hasMatchedWork;
    [ObservableProperty] private string _matchText = "未识别";
    [ObservableProperty] private string _confidenceText = string.Empty;

    [ObservableProperty] private string _sceneName = "无";
    [ObservableProperty] private string _suggestedScene = string.Empty;
    [ObservableProperty] private string _decisionReason = string.Empty;

    private List<Work> _allWorks = [];
    [ObservableProperty] private string _workSearchQuery = string.Empty;
    [ObservableProperty] private ObservableCollection<Work> _works = [];
    [ObservableProperty] private Work? _selectedWork;
    [ObservableProperty] private ObservableCollection<Scene> _workScenes = [];
    [ObservableProperty] private Scene? _selectedScene;
    [ObservableProperty] private bool _hasWorkScenes;

    partial void OnWorkSearchQueryChanged(string value) => ApplyWorkFilter();

    partial void OnSelectedWorkChanged(Work? value) => RefreshWorkScenes(value);

    [ObservableProperty] private bool _hasLyricsImporter;

    [ObservableProperty] private string _lyricLine1 = string.Empty;
    [ObservableProperty] private string _lyricLine2 = string.Empty;
    [ObservableProperty] private bool _hasLyricLine;
    [ObservableProperty] private bool _hasLyricLine2;

    [RelayCommand]
    private void AutoMatchLyrics()
    {
        var onlineLyrics = _host.Loaded
            .OfType<ILyricsPlugin>()
            .FirstOrDefault(p => string.Equals(p.Id, "lyrics", StringComparison.OrdinalIgnoreCase))
            ?? _host.Loaded.OfType<ILyricsPlugin>()
                .FirstOrDefault(p => !string.Equals(p.Id, "local-lyrics", StringComparison.OrdinalIgnoreCase));

        if (onlineLyrics is not null)
            OpenLyricsSettingsRequested?.Invoke(this, onlineLyrics.Id);
        else
            InstallOnlineLyricsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task PlayPauseAsync() => _runtime.TryPlayPauseAsync();

    [RelayCommand]
    private Task PreviousTrackAsync() => _runtime.TryPreviousAsync();

    [RelayCommand]
    private Task NextTrackAsync() => _runtime.TryNextAsync();

    [RelayCommand]
    private void LinkWork()
    {
        if (_runtime.State.TrackId is null)
        {
            ShowFeedback("当前没有可关联的歌曲");
            return;
        }

        if (SelectedWork is null)
        {
            ShowFeedback("先在下拉里选一个作品");
            return;
        }

        _runtime.LinkCurrentTrackToWork(SelectedWork.Id);
        ShowFeedback($"已关联到「{SelectedWork.Name}」");
    }

    [RelayCommand]
    private void UnlinkWork()
    {
        if (_runtime.State.TrackId is null) return;

        _runtime.UnlinkCurrentTrack();
        ShowFeedback("已解除关联");
    }

    [RelayCommand]
    private async Task ApplySelectedSceneAsync()
    {
        if (SelectedScene is null)
        {
            ShowFeedback("先在下拉里选一个场景");
            return;
        }

        var error = await _runtime.ApplySceneAsync(SelectedScene.Id);
        ShowFeedback(error is null ? $"已切换到场景「{SelectedScene.Name}」" : error);
    }

    [RelayCommand]
    private void OpenLibrary()
    {
        if (_runtime.State.Match.Work is { } work) LibraryRequested?.Invoke(this, work.Id);
    }

    /// <summary>
    /// 一键配壁纸：本地文件。作品和场景全在后台补齐，用户只挑一个文件。
    /// </summary>
    [RelayCommand]
    private async Task AssignLocalWallpaperAsync()
    {
        if (_runtime.State.TrackId is null)
        {
            ShowFeedback("先播放一首歌，再配壁纸");
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "给这首歌选一张壁纸",
            Filter = "视频|*.mp4;*.webm;*.mkv;*.mov;*.avi|图片 / GIF|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|网页|*.html;*.htm|所有文件|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        var path = dialog.FileName;
        var type = ResolveType(path);

        if (type == SceneResourceType.Video && !MpvLibrary.IsAvailable())
        {
            ShowFeedback("视频需要 libmpv，去插件中心安装。");
            return;
        }

        await AssignAsync(path, type);
    }

    /// <summary>一键配壁纸：从 B 站挑一条，下完直接挂到当前这首歌上。</summary>
    [RelayCommand]
    private async Task AssignBiliWallpaperAsync()
    {
        if (_runtime.State.TrackId is null)
        {
            ShowFeedback("先播放一首歌，再配壁纸");
            return;
        }

        var source = _host.VideoSources.FirstOrDefault();
        if (source is null)
        {
            ShowFeedback("没有视频源插件，去插件中心装一个");
            return;
        }

        if (!MpvLibrary.IsAvailable())
        {
            ShowFeedback("视频需要 libmpv，去插件中心安装。");
            return;
        }

        var window = new BiliVideoPickerWindow(source, MpvLibrary.ResolvePath(), _runtime,
            nowPlayingTitle: _runtime.State.Playback.Title);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() == true && !string.IsNullOrEmpty(window.SelectedPath))
            await AssignAsync(window.SelectedPath, SceneResourceType.Video);
    }

    private async Task AssignAsync(string path, SceneResourceType type)
    {
        try
        {
            var workName = await _runtime.AssignWallpaperToCurrentTrackAsync(path, type);
            ShowFeedback($"已配到「{workName}」");
        }
        catch (Exception exception)
        {
            ShowFeedback(exception.Message);
        }
    }

    /// <summary>
    /// 导入字幕文件当歌词：文件类型按插件声明拼，解析结果交给桌面歌词，
    /// 来源是啥主程序不管。没有认领扩展名的插件时按钮根本不出现。
    /// </summary>
    [RelayCommand]
    private async Task ImportSubtitleAsync()
    {
        var extensions = _host.LyricsImporters
            .SelectMany(plugin => plugin.Extensions)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (extensions.Count == 0)
        {
            ShowFeedback("没有插件能解析字幕文件");
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选一个字幕文件",
            Filter = $"字幕文件|{string.Join(';', extensions)}|所有文件|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        ShowFeedback(await _lyricsBoard.ImportAsync(dialog.FileName));
    }

    /// <summary>按扩展名判断资源类型，选文件时已经按这三类过滤，兜底给视频。</summary>
    private static SceneResourceType ResolveType(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();

        if (extension is ".html" or ".htm") return SceneResourceType.Web;
        if (extension is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif") return SceneResourceType.Image;

        return SceneResourceType.Video;
    }

    public void Refresh()
    {
        _allWorks = _runtime.Library.GetWorks().ToList();
        ApplyWorkFilter();

        // 切到这一页时状态可能早就定了，没有新的状态事件，得自己把下拉同步一次。
        SyncSelectedWork(_runtime.State.Match.Work);

        // 插件装卸过后有没有字幕导入跟着变，按钮只在有插件认领时出现。
        HasLyricsImporter = _host.LyricsImporters.Any();

        if (_host.LyricsPlugins.Count == 0)
        {
            LyricLine1 = string.Empty;
            LyricLine2 = string.Empty;
            HasLyricLine = false;
            HasLyricLine2 = false;
        }
    }

    private void ApplyWorkFilter()
    {
        var keyword = WorkSearchQuery.Trim();
        var filtered = string.IsNullOrEmpty(keyword)
            ? _allWorks
            : _allWorks.Where(w =>
                w.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                (w.Aliases?.Any(a => a.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ?? false))
                .ToList();

        var previousId = SelectedWork?.Id;
        Works = new ObservableCollection<Work>(filtered);

        if (previousId is not null)
        {
            var keep = Works.FirstOrDefault(w => w.Id == previousId);
            if (keep is not null)
            {
                SelectedWork = keep;
                return;
            }
        }

        // 输入搜索词后自动选中第一条匹配作品，顺手把它的场景也拉出来。
        SelectedWork = string.IsNullOrEmpty(keyword) ? null : Works.FirstOrDefault();
    }

    private void RefreshWorkScenes(Work? work)
    {
        if (work is null)
        {
            WorkScenes = [];
            SelectedScene = null;
            HasWorkScenes = false;
            return;
        }

        var scenes = _runtime.Library.GetScenes(work.Id);
        WorkScenes = new ObservableCollection<Scene>(scenes);
        HasWorkScenes = scenes.Count > 0;

        var currentSceneId = _runtime.State.CurrentScene?.Id;
        SelectedScene = scenes.FirstOrDefault(s => s.Id == currentSceneId)
            ?? scenes.FirstOrDefault(s => s.IsDefault)
            ?? scenes.FirstOrDefault();
    }

    public void ApplyState(RadioState state)
    {
        var playback = state.Playback;

        Title = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "没有正在播放的音乐";
        Artist = string.IsNullOrWhiteSpace(playback.Artist) ? "—" : playback.Artist;
        Album = string.IsNullOrWhiteSpace(playback.Album) ? "—" : playback.Album;
        SourceName = string.IsNullOrWhiteSpace(playback.SourceName) ? "—" : playback.SourceName;
        var playing = playback.HasSession && playback.IsPlaying;
        HasSession = playback.HasSession;
        IsPlaying = playing;
        PlaybackText = !playback.HasSession ? "无媒体" : playing ? "播放中" : "已暂停";

        // 封面字节没变就不重建 BitmapImage，避免普通状态刷新重复触发淡入动画。
        if (!ReferenceEquals(_lastArtworkBytes, playback.Artwork))
        {
            _lastArtworkBytes = playback.Artwork;
            Cover = ArtworkImage.Create(playback.Artwork);
            HasCover = Cover is not null;
        }

        HasMatchedWork = state.Match.Work is not null;
        WorkName = state.Match.Work?.Name ?? "未识别";
        MatchText = state.Match.Kind switch
        {
            MatchKind.Manual => "手动关联",
            MatchKind.Exact => "曲库命中",
            MatchKind.Alias => "别名命中",
            _ => "未识别"
        };
        ConfidenceText = state.Match.Matched ? $"{state.Match.Confidence:P0}" : "—";

        SceneName = state.CurrentScene is null ? "未应用" : $"{state.CurrentScene.WorkName} / {state.CurrentScene.Name}";
        SuggestedScene = state.SuggestedScene is null || state.SuggestedScene.Id == state.CurrentScene?.Id
            ? "—"
            : state.SuggestedScene.Name;
        DecisionReason = state.DecisionReason;

        var trackKey = $"{playback.Title}\u001F{playback.Artist}";
        var trackChanged = !string.Equals(trackKey, _lastTrackKey, StringComparison.Ordinal);
        if (trackChanged)
        {
            _lastTrackKey = trackKey;
        }

        var matchedWorkId = state.Match.Work?.Id;
        var matchChanged = matchedWorkId != _lastMatchedWorkId;
        _lastMatchedWorkId = matchedWorkId;

        if (trackChanged || matchChanged)
            SyncSelectedWork(state.Match.Work);
    }

    /// <summary>切歌或识别结果变化时同步下拉框：命中就切过去，未识别则清空，绝不残留上一首歌的作品。</summary>
    private void SyncSelectedWork(Work? work)
    {
        if (work is null)
        {
            SelectedWork = null;
            return;
        }

        var found = Works.FirstOrDefault(item => item.Id == work.Id);
        if (found is null)
        {
            _allWorks = _runtime.Library.GetWorks().ToList();
            if (!string.IsNullOrWhiteSpace(WorkSearchQuery))
                WorkSearchQuery = string.Empty;
            else
                ApplyWorkFilter();
            found = Works.FirstOrDefault(item => item.Id == work.Id);
        }

        SelectedWork = found;
        RefreshWorkScenes(found);
    }

    private static void ShowFeedback(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Application.Current?.Dispatcher.InvokeAsync(() =>
            (Application.Current.MainWindow as MainWindow)?.ShowToast(message));
    }
}
