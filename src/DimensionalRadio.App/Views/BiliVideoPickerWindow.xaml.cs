using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 选视频壁纸的面板：搜 B 站、看分P、先预览再下载，下载任务各走各的进度条。
///
/// 只认插件契约，不直接碰 B 站 —— 换一个视频源插件照样能用。
/// 插件没实现分P/预览那一层的话，这里退化成"整条视频一个下载按钮"。
/// </summary>
public partial class BiliVideoPickerWindow : Window
{
    /// <summary>同时最多下两个：再多就互相抢带宽，进度条反而都不动。</summary>
    private const int MaxConcurrentDownloads = 2;

    /// <summary>下载连续 45 秒无进度推进判定卡死超时，单任务总时长上限 10 分钟。</summary>
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DownloadMaxDuration = TimeSpan.FromMinutes(10);

    private readonly IVideoSourcePlugin _source;
    private readonly IVideoPanelPlugin? _panel;
    private readonly RadioRuntime _runtime;
    private readonly MpvPreviewPlayer _player;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _downloadGate = new(MaxConcurrentDownloads, MaxConcurrentDownloads);
    private readonly DispatcherTimer _previewTimer;
    private readonly DispatcherTimer _audioTimer;
    private readonly ObservableCollection<PickerDownload> _queue = [];
    private readonly Dictionary<string, PickerDownload> _downloadsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _nowPlayingTitle;

    private int _searchToken;
    private int _partsToken;
    private bool _seeking;
    private bool _ready;
    private PickerPart? _playingPart;
    private string? _playingUrl;

    public BiliVideoPickerWindow(IVideoSourcePlugin source, string mpvDllPath, RadioRuntime runtime,
        string? initialKeyword = null, string? nowPlayingTitle = null)
    {
        InitializeComponent();

        _source = source;
        _panel = source as IVideoPanelPlugin;
        _runtime = runtime;

        var settings = runtime.Settings;
        var quality = new MpvQualityOptions(settings.EnableVsr, settings.EnableRtxHdr, settings.EnableNis);
        _player = new MpvPreviewPlayer(mpvDllPath, settings.PreviewVolume, settings.PreviewMuted, settings.PreviewSpeed, quality);
        _nowPlayingTitle = nowPlayingTitle?.Trim();

        QueueList.ItemsSource = _queue;

        // 有任务就把队列条拉出来，任务清空再收起。
        _queue.CollectionChanged += (_, _) =>
        {
            QueuePanel.Visibility = _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            QueueHint.Text = $"{_queue.Count} 个任务";
        };

        PreviewHost.HandleCreated += handle =>
        {
            if (!_player.Attach(handle)) PreviewHint.Text = "预览启动失败";
        };
        PreviewHint.Text = _player.IsAvailable ? "选一集点「预览」" : "没找到 libmpv，预览用不了";

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _previewTimer.Tick += (_, _) => UpdatePreview();
        _previewTimer.Start();

        // 拖音量时值一直在跳，停手 400 毫秒再写进设置。
        _audioTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _audioTimer.Tick += (_, _) =>
        {
            _audioTimer.Stop();
            PersistAudio();
        };

        VolumeSlider.Value = settings.PreviewVolume;
        VolumeSlider.ValueChanged += OnVolumeChanged;
        FillSpeeds(settings.PreviewSpeed);

        _ready = true;
        UpdateMuteIcon();

        if (!string.IsNullOrWhiteSpace(initialKeyword))
        {
            KeywordBox.Text = initialKeyword;
            Loaded += async (_, _) => await SearchAsync(initialKeyword);
        }
    }

    /// <summary>最后点了"用作壁纸"的那个文件。调用方拿它去填场景。</summary>
    public string? SelectedPath { get; private set; }

    private async void SearchClicked(object sender, RoutedEventArgs e) => await SearchAsync(KeywordBox.Text);

    /// <summary>把正在播放的歌名直接填进搜索框，顺手搜一把。</summary>
    private void ImportTitleClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_nowPlayingTitle))
        {
            SearchHint.Text = "现在没有正在播放的歌，手动输吧";
            return;
        }

        KeywordBox.Text = _nowPlayingTitle;
        KeywordBox.Focus();
        _ = SearchAsync(_nowPlayingTitle);
    }

    private async void OnKeywordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SearchAsync(KeywordBox.Text);
    }

    private async Task SearchAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return;

        var token = ++_searchToken;

        SearchHint.Text = "正在搜索…";
        VideoList.ItemsSource = null;
        PartsList.ItemsSource = null;
        PartsHint.Text = string.Empty;

        try
        {
            var results = await _source.SearchAsync(keyword, _lifetime.Token);
            if (token != _searchToken) return;

            VideoList.ItemsSource = results.Select(video => new PickerVideo(video)).ToArray();
            SearchHint.Text = results.Count > 0 ? $"找到 {results.Count} 条" : "没搜到，换个关键词";

            // 选了关键词就是要看片子，顺手把第一条读出来，省一次点击。
            if (results.Count > 0) VideoList.SelectedIndex = 0;
        }
        catch (OperationCanceledException)
        {
            // 窗口关了，不用管。
        }
        catch (Exception exception)
        {
            if (token == _searchToken) SearchHint.Text = exception.Message;
        }
    }

    private async void OnVideoSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PartsList.ItemsSource = null;
        PartsHint.Text = string.Empty;

        if (VideoList.SelectedItem is not PickerVideo row) return;

        var token = ++_partsToken;
        PartsHint.Text = "正在读分P…";

        try
        {
            IReadOnlyList<SourcePart> parts = _panel is not null
                ? await _panel.GetPartsAsync(row.Video, _lifetime.Token)
                : [new SourcePart(row.Video.Id, 1, row.Video.Title, row.Video.Duration)];

            if (token != _partsToken) return;

            PartsList.ItemsSource = parts.Select(part =>
            {
                var item = new PickerPart(row.Video, part);
                if (_downloadsByKey.TryGetValue(DownloadKey(row.Video, part), out var existing))
                    item.ApplyDownloadState(existing.State);
                return item;
            }).ToArray();
            PartsHint.Text = parts.Count > 1 ? $"共 {parts.Count} P" : string.Empty;
        }
        catch (OperationCanceledException)
        {
            // 窗口关了，不用管。
        }
        catch (Exception exception)
        {
            if (token == _partsToken) PartsHint.Text = exception.Message;
        }
    }

    private async void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PickerPart row }) return;
        if (_panel is null) return;

        if (!_player.IsAvailable)
        {
            PreviewHint.Text = "没找到 libmpv，预览用不了";
            return;
        }

        PreviewHint.Text = "正在取预览地址…";
        _playingPart = row;

        try
        {
            var url = await _panel.GetPreviewUrlAsync(row.Video, row.Part, _lifetime.Token);
            if (string.IsNullOrWhiteSpace(url))
            {
                PreviewHint.Text = "没有预览地址";
                return;
            }

            _playingUrl = url;

            if (!_player.Play(url))
            {
                PreviewHint.Text = "播放器启动失败";
                return;
            }

            PlayPauseButton.IsEnabled = true;
            SetPlayIcon(true);
            RewindButton.IsEnabled = true;
            ForwardButton.IsEnabled = true;
            SeekSlider.IsEnabled = true;
            SeekSlider.Value = 0;
            PreviewHint.Text = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // 窗口关了，不用管。
        }
        catch (Exception exception)
        {
            PreviewHint.Text = exception.Message;
        }
    }

    private void PlayPauseClicked(object sender, RoutedEventArgs e)
    {
        if (_playingUrl is null) return;

        if (_player.Ended)
        {
            _player.Play(_playingUrl);
            SetPlayIcon(true);
            SeekSlider.Value = 0;
            PreviewHint.Text = string.Empty;
            return;
        }

        var paused = !_player.IsPaused;
        _player.SetPaused(paused);
        SetPlayIcon(!paused);
    }

    private void RewindClicked(object sender, RoutedEventArgs e) => _player.SeekRelative(-10);

    private void ForwardClicked(object sender, RoutedEventArgs e) => _player.SeekRelative(10);

    private void MuteClicked(object sender, RoutedEventArgs e) => ToggleMute();

    /// <summary>倍速下拉：内容写成「1.25x」，去掉尾巴那截转回数字。</summary>
    private void SpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || SpeedBox.SelectedItem is not string text) return;

        _player.Speed = SpeedOf(text);
        SaveAudioSoon();
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;

        _player.Volume = e.NewValue;
        UpdateMuteIcon();
        SaveAudioSoon();
    }

    /// <summary>空格播放暂停、左右跳五秒、上下调音量、M 静音。焦点在输入框时全让开。</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase or ComboBox) return;

        switch (e.Key)
        {
            case Key.Space when _playingUrl is not null:
                PlayPauseClicked(this, e);
                break;

            case Key.Left when _playingUrl is not null:
                _player.SeekRelative(-5);
                break;

            case Key.Right when _playingUrl is not null:
                _player.SeekRelative(5);
                break;

            case Key.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5);
                break;

            case Key.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5);
                break;

            case Key.M:
                ToggleMute();
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    private void ToggleMute()
    {
        _player.Muted = !_player.Muted;
        UpdateMuteIcon();
        SaveAudioSoon();
    }

    /// <summary>暂停中显示播放三角，播放中显示两条竖杠。</summary>
    private void SetPlayIcon(bool playing) => PlayIcon.Text = playing ? "\uE769" : "\uE768";

    /// <summary>静音或者音量拉到 0，喇叭换成打叉的那个。</summary>
    private void UpdateMuteIcon() =>
        MuteIcon.Text = _player.Muted || VolumeSlider.Value <= 0 ? "\uE74F" : "\uE767";

    private void FillSpeeds(double current)
    {
        var speeds = new[] { 0.75, 1.0, 1.25, 1.5, 2.0 };
        var labels = speeds.Select(speed => $"{speed:0.##}x").ToArray();

        SpeedBox.ItemsSource = labels;
        SpeedBox.SelectedItem = labels.OrderBy(label => Math.Abs(SpeedOf(label) - current)).First();
    }

    private static double SpeedOf(string label) =>
        double.TryParse(label.TrimEnd('x'), out var value) ? value : 1;

    private void SaveAudioSoon()
    {
        _audioTimer.Stop();
        _audioTimer.Start();
    }

    /// <summary>音量、静音和倍速记在设置里，下次打开窗口还是上次那样。</summary>
    private void PersistAudio()
    {
        try
        {
            _runtime.SavePreviewAudio(_player.Volume, _player.Muted, _player.Speed);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("预览的音量和倍速没存上", exception);
        }
    }

    /// <summary>按住滑块先暂停跟随，松手才真的跳，不然播放位置一直把滑块拽回去。</summary>
    private void OnSeekStart(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekEnd(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        if (_playingUrl is null) return;

        _player.SeekAbsolute(SeekSlider.Value);
        PreviewHint.Text = string.Empty;
    }

    /// <summary>预览是网络流，每次切P 都重新拉一次地址，旧 URL 有时效。</summary>
    private void UpdatePreview()
    {
        if (_playingPart is null) return;

        _player.Pump();

        if (_player.Ended)
        {
            TimeText.Text = "--:--";
            PreviewHint.Text = "播完了";
            SetPlayIcon(false);
            SeekSlider.Value = SeekSlider.Maximum;
            return;
        }

        var position = _player.Position;
        var duration = _player.Duration;

        // 缓冲提示只占自己那一格，别把"播完了""播放失败"盖掉。
        if (PreviewHint.Text is "" or "缓冲中…")
            PreviewHint.Text = _player.Buffering ? "缓冲中…" : string.Empty;

        TimeText.Text = position is > 0 && duration is > 0
            ? $"{FormatTime(position.Value)} / {FormatTime(duration.Value)}"
            : "--:--";

        // 手正按在滑块上，别去改它的值。
        if (_seeking) return;

        if (duration is > 0)
        {
            SeekSlider.Maximum = duration.Value;
            SeekSlider.Value = Math.Clamp(position ?? 0, 0, duration.Value);
        }
    }

    private static string DownloadKey(SourceVideo video, SourcePart? part) =>
        $"{video.Id}|{part?.Id ?? string.Empty}";

    private void SyncPartRow(string key, PickerDownloadState state)
    {
        if (PartsList.ItemsSource is not IEnumerable<PickerPart> rows) return;
        foreach (var row in rows)
        {
            if (string.Equals(DownloadKey(row.Video, row.Part), key, StringComparison.OrdinalIgnoreCase))
                row.ApplyDownloadState(state);
        }
    }

    private void DownloadClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PickerPart row }) return;

        var key = DownloadKey(row.Video, row.Part);
        // 排队中、下载中、已下载均禁止重复触发，防止多线程争抢同一目标文件。
        if (_downloadsByKey.TryGetValue(key, out var existing) &&
            existing.State is PickerDownloadState.Queued or PickerDownloadState.Downloading or PickerDownloadState.Completed)
            return;

        _ = StartDownloadAsync(row.Video, row.Part, key);
    }

    private async Task StartDownloadAsync(SourceVideo video, SourcePart? part, string key)
    {
        if (_downloadsByKey.TryGetValue(key, out var oldJob))
            _queue.Remove(oldJob);

        var job = new PickerDownload(video, part);
        _downloadsByKey[key] = job;
        _queue.Add(job);
        SyncPartRow(key, PickerDownloadState.Queued);

        try
        {
            await _downloadGate.WaitAsync(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            job.State = PickerDownloadState.Failed;
            job.Status = "已取消";
            SyncPartRow(key, job.State);
            return;
        }

        using var maxCts = new CancellationTokenSource(DownloadMaxDuration);
        using var stallCts = new CancellationTokenSource(DownloadStallTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetime.Token, maxCts.Token, stallCts.Token);

        try
        {
            job.State = PickerDownloadState.Downloading;
            job.Status = "下载中…";
            SyncPartRow(key, job.State);

            var folder = _runtime.Settings.VideoDirectory;
            Directory.CreateDirectory(folder);
            var progress = new Progress<double>(value =>
            {
                job.Progress = value;
                try { stallCts.CancelAfter(DownloadStallTimeout); } catch (ObjectDisposedException) { }
            });

            var result = part is not null && _panel is not null
                ? await _panel.DownloadPartAsync(video, part, folder, progress, linkedCts.Token)
                : await _source.DownloadAsync(video, folder, progress, linkedCts.Token);

            job.Path = result.Path;
            job.Progress = 1;
            job.State = PickerDownloadState.Completed;
            job.Status = result.Quality;
            job.CanUse = true;
            SyncPartRow(key, job.State);
        }
        catch (OperationCanceledException)
        {
            job.State = PickerDownloadState.Failed;
            if (_lifetime.IsCancellationRequested)
            {
                job.Status = "已取消";
            }
            else
            {
                job.Status = "下载超时";
                QueueHint.Text = $"「{job.Title}」长时间无响应已自动取消，可重试";
                RadioLog.Warn($"下载「{job.Title}」超时取消");
            }
            SyncPartRow(key, job.State);
        }
        catch (Exception exception)
        {
            job.State = PickerDownloadState.Failed;
            job.Status = "失败";
            QueueHint.Text = $"「{job.Title}」没下成：{exception.Message}";
            RadioLog.Warn($"下载「{job.Title}」失败", exception);
            SyncPartRow(key, job.State);
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private void ToggleQueueClicked(object sender, RoutedEventArgs e)
    {
        var expanded = QueueScroll.Visibility == Visibility.Visible;
        QueueScroll.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        QueueToggleButton.Content = expanded ? "展开" : "收起";
    }

    private void UseClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PickerDownload job }) return;
        if (string.IsNullOrEmpty(job.Path)) return;

        SelectedPath = job.Path;
        DialogResult = true;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => DialogResult = false;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);

        // 窗口一关就把声音掐掉，别等 mpv 慢慢收尾，不然人走了歌还在响。
        _previewTimer.Stop();
        _audioTimer.Stop();
        PersistAudio();
        _player.Stop();
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();

        // 碰上卡住的网络流，mpv 的终止调用会一直等，丢到后台去收，界面该关就关。
        var player = _player;
        _ = Task.Run(() =>
        {
            try
            {
                player.Dispose();
            }
            catch (Exception exception)
            {
                RadioLog.Warn("预览播放器释放失败", exception);
            }
        });

        base.OnClosed(e);
    }

    private static string FormatTime(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);

        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }
}

/// <summary>左边结果列表的一行。</summary>
public sealed class PickerVideo(SourceVideo video)
{
    public SourceVideo Video { get; } = video;

    public string Title => Video.Title;
    public string Author => Video.Author;
    public string Duration => Video.Duration;
    public string? Cover => Video.CoverUrl;
}

public enum PickerDownloadState
{
    Idle,
    Queued,
    Downloading,
    Completed,
    Failed
}

/// <summary>右边分P 列表的一行。</summary>
public sealed partial class PickerPart(SourceVideo video, SourcePart part) : ObservableObject
{
    public SourceVideo Video { get; } = video;
    public SourcePart Part { get; } = part;

    public string Label => $"P{Part.Page} · {Part.Title}";
    public string Duration => Part.Duration;

    [ObservableProperty] private PickerDownloadState _downloadState = PickerDownloadState.Idle;

    public bool CanDownload => DownloadState is PickerDownloadState.Idle or PickerDownloadState.Failed;

    public string DownloadButtonText => DownloadState switch
    {
        PickerDownloadState.Queued => "排队中",
        PickerDownloadState.Downloading => "下载中…",
        PickerDownloadState.Completed => "已下载",
        PickerDownloadState.Failed => "重试",
        _ => "下载"
    };

    public void ApplyDownloadState(PickerDownloadState state) => DownloadState = state;

    partial void OnDownloadStateChanged(PickerDownloadState value)
    {
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(DownloadButtonText));
    }
}

/// <summary>下载队列的一行。一个任务一条进度条。</summary>
public sealed partial class PickerDownload : ObservableObject
{
    public PickerDownload(SourceVideo video, SourcePart? part)
    {
        Video = video;
        Part = part;
    }

    public SourceVideo Video { get; }
    public SourcePart? Part { get; }

    public string Title => Part is null ? Video.Title : $"P{Part.Page} · {Part.Title}";

    public PickerDownloadState State { get; set; } = PickerDownloadState.Queued;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "排队中";
    [ObservableProperty] private bool _canUse;
    [ObservableProperty] private string? _path;

    public string PercentText => $"{Progress:P0}";

    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(PercentText));
}
