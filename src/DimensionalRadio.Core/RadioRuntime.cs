using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using DimensionalRadio.Core.Context;
using DimensionalRadio.Core.Media;
using DimensionalRadio.Core.Media.Playback;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core;

/// <summary>
/// 把整条链路串起来：读媒体 → 洗数据 → 查作品 → 挑场景 → 调壁纸 → 通知界面。
///
/// 所有状态变化都从这一处发布，界面只订阅 <see cref="StateChanged"/>，不自己拼数据、不自己查库。
/// 事件可能来自任意线程，订阅方负责封送。
/// </summary>
public sealed class RadioRuntime : IDisposable
{
    private static readonly TimeSpan MediaReadTimeout = TimeSpan.FromSeconds(3);
    private static readonly HttpClient CoverHttp = new() { Timeout = TimeSpan.FromSeconds(6) };

    private readonly ConcurrentDictionary<string, byte[]> _hdCoverCache = new(StringComparer.Ordinal);
    private string? _fetchingCoverUrl;

    private readonly SmtcMediaMonitor _monitor = new();
    private readonly LibraryStore _store;
    private readonly SettingsStore _settings;
    private readonly WorkMatcher _matcher;
    private readonly SceneDispatcher _dispatcher;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    // 补进度用的读取器。只认网易云和酷狗，别的播放器直接走 SMTC。
    private readonly IPlaybackSupplement[] _supplements =
    [
        new NetEasePlaybackSupplement(),
        new KuGouPlaybackSupplement()
    ];

    private Task _progressLoop = Task.CompletedTask;
    private int _progressTicks;

    private IWallpaperProvider _wallpaper;
    private LibraryTrack? _currentTrack;
    private MatchResult _match = MatchResult.Unmatched;
    private RadioState _state = RadioState.Empty;
    private DateTimeOffset _lastSwitchAt = DateTimeOffset.MinValue;
    private string _lastDecisionReason = string.Empty;

    /// <summary>上次同步给壁纸的播放状态。变了才发一次命令，不每帧刷。</summary>
    private bool? _syncedPlaying;

    /// <summary>前台检测到全屏应用/游戏时临时暂停壁纸。</summary>
    private bool _pausedByFullscreen;

    /// <summary>用户通过托盘或快捷键手动暂停壁纸。</summary>
    private bool _manualWallpaperPaused;

    private CancellationTokenSource? _playbackSyncCts;

    /// <summary>手动摆过的偏差：壁纸位置 = 音乐位置 + 这个值。</summary>
    private double _wallpaperOffset;

    /// <summary>当前这条视频有记忆偏差，校准目标换成用户的偏差，不走自动策略。</summary>
    private bool _manualOffsetActive;

    /// <summary>桌面上的场景是用户手动点上去的。切到下一首之前不动它。</summary>
    private bool _manualOverride;

    private int _refreshing;
    private int _pendingRefresh;
    private bool _monitoring;
    private bool _disposed;

    public RadioRuntime(LibraryStore store, SettingsStore settings)
    {
        _store = store;
        _settings = settings;
        _matcher = new WorkMatcher(store);
        _dispatcher = new SceneDispatcher(store);
        _wallpaper = CreateWallpaper(settings.Current);
        _monitor.IgnoreBrowserSessions = settings.Current.IgnoreBrowserSmtc;

        _monitor.Changed += (_, _) => RequestRefresh();
    }

    /// <summary>壁纸后端固定在进程内的 libmpv，DLL 由插件中心装到数据目录。</summary>
    private static IWallpaperProvider CreateWallpaper(RadioSettings settings)
    {
        var dll = MpvLibrary.ResolvePath();

        var mpv = new MpvWallpaperProvider(dll, settings.WallpaperMonitor);
        mpv.UpdateQuality(MpvQualityOptions.FromSettings(settings));

        RadioLog.Info(mpv.IsAvailable
            ? $"壁纸后端：libmpv（{dll}）"
            : $"壁纸后端：没有找到 libmpv DLL（{dll}），插件中心可以装");
        return mpv;
    }

    public event EventHandler<RadioState>? StateChanged;

    public RadioState State => Volatile.Read(ref _state);
    public LibraryStore Library => _store;
    public RadioSettings Settings => _settings.Current;
    public IWallpaperProvider Wallpaper => _wallpaper;

    /// <summary>让壁纸后端把桌面当前画面存成一张图，首页拿去做场景预览。</summary>
    public bool TryCaptureWallpaperFrame(string resourcePath, string imagePath) =>
        _wallpaper is MpvWallpaperProvider mpv && mpv.TryCaptureFrame(resourcePath, imagePath);
    public bool IsMonitoring => _monitoring;
    public bool IsWallpaperManuallyPaused => _manualWallpaperPaused;

    /// <summary>手动暂停或恢复壁纸渲染（供托盘菜单和全局快捷键复用）。</summary>
    public void ToggleWallpaperPaused()
    {
        _manualWallpaperPaused = !_manualWallpaperPaused;
        RadioLog.Info(_manualWallpaperPaused ? "用户手动暂停壁纸" : "用户手动恢复壁纸");
        if (_state.CurrentScene is not null)
            SyncWallpaperPlayback(EffectiveWallpaperShouldPlay());
    }

    private bool EffectiveWallpaperShouldPlay(bool? playbackPlaying = null)
    {
        if (_manualWallpaperPaused) return false;
        if (Settings.PauseOnFullscreen && _pausedByFullscreen) return false;
        return playbackPlaying ?? (State.Playback.HasSession && State.Playback.IsPlaying);
    }

    /// <summary>向当前外部播放器发送 SMTC 播控指令。</summary>
    public Task<bool> TryPlayPauseAsync() => _monitor.TryPlayPauseAsync();
    public Task<bool> TryPreviousAsync() => _monitor.TryPreviousAsync();
    public Task<bool> TryNextAsync() => _monitor.TryNextAsync();
    public Task<bool> TrySeekAsync(double seconds) => _monitor.TrySeekAsync(seconds);

    /// <summary>开始监听系统媒体。重复调用无副作用。</summary>
    public void StartMonitoring()
    {
        if (_monitoring || _disposed) return;

        _monitor.Start();
        _monitoring = true;
        RequestRefresh();
        _progressLoop = Task.Run(ProgressLoopAsync);
        RadioLog.Info("开始监听系统媒体");
    }

    /// <summary>
    /// 每半秒问一次补充器。读到了就悄悄改进度，不发状态事件 —— 界面自己的节拍会来读 State。
    /// </summary>
    private async Task ProgressLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));

        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
            {
                if (_disposed) return;

                try
                {
                    // 每三拍（约 1.5 秒）用播放器自己报的时间轴纠一次偏。
                    if (++_progressTicks % 3 == 0) CalibrateProgress();

                    // 每两拍（约 1 秒）检查一次前台是否进入/退出全屏应用，自动暂停或恢复壁纸。
                    if (_progressTicks % 2 == 0)
                    {
                        CheckFullscreenPause();
                        CheckPreviewFinished();
                    }

                    PumpProgress();
                }
                catch (Exception exception)
                {
                    RadioLog.Warn("补充播放进度时出错", exception);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 退出时正常结束。
        }
    }

    private string _artworkRetryKey = string.Empty;
    private int _artworkRetryCount;

    /// <summary>
    /// 拿 SMTC 的真实时间轴覆盖掉插值结果。暂停久了再继续、拖动进度条这些情况，
    /// 只靠插值会算出一个越来越离谱的位置，这里每 1.5 秒拉回正轨。
    /// 同时顺手兜底两件事：冷启动漏认会话补刷、播放器封面晚到补刷（每首歌最多补试 3 次）。
    /// </summary>
    private void CalibrateProgress()
    {
        var current = State;
        if (!current.Playback.HasSession)
        {
            if (_monitor.HasAnySession()) RequestRefresh();
            return;
        }

        if (current.Playback.Artwork is not { Length: > 0 })
        {
            var key = $"{current.Playback.SourceId}\u0001{current.Playback.Title}\u0001{current.Playback.Artist}";
            if (!string.Equals(key, _artworkRetryKey, StringComparison.Ordinal))
            {
                _artworkRetryKey = key;
                _artworkRetryCount = 0;
            }

            if (_artworkRetryCount < 3)
            {
                _artworkRetryCount++;
                RequestRefresh();
            }
        }

        // 壁纸跟随只看播放快照，哪一种播放器都该对齐 —— 这里不能放在补充器的早退后面。
        SyncWallpaperProgress(current.Playback);

        // 有内存补充器的播放器，时间轴以补充器为准，别让 SMTC 的读数打架。
        if (_supplements.Any(item => item.Matches(current.Playback.SourceId))) return;

        if (_monitor.ReadTimeline() is not { } timeline) return;

        Volatile.Write(ref _state, current with
        {
            Playback = current.Playback with
            {
                // 切歌瞬间 QQ 音乐常先发新歌名再更新 Timeline，首帧可能拿到上一首歌的旧时长；
                // ReadTimeline 已经过 SanitizeDuration 过滤异常假时长，合法的新时长必须及时覆盖进来。
                DurationSeconds = timeline.Duration,
                PositionSeconds = timeline.Position,
                TimelineUpdatedAt = timeline.ReportedAt
            }
        });
    }

    private void CheckFullscreenPause()
    {
        var fullscreen = Settings.PauseOnFullscreen && FullscreenDetector.IsForegroundFullscreen();
        if (fullscreen == _pausedByFullscreen) return;

        _pausedByFullscreen = fullscreen;
        RadioLog.Info(fullscreen
            ? $"检测到全屏应用，自动暂停壁纸 [{FullscreenDetector.DescribeForeground()}]"
            : $"全屏应用退出，恢复壁纸 [{FullscreenDetector.DescribeForeground()}]");
        if (_state.CurrentScene is not null)
            SyncWallpaperPlayback(EffectiveWallpaperShouldPlay());
    }

    /// <summary>
    /// 把播放状态同步给壁纸。切歌时播放器状态会抖几下，所以先等 400 毫秒稳定下来，
    /// 期间又变了就取消上一次，只发最后一条 —— 不然 --play 和 --pause 会乱序抢着执行。
    /// </summary>
    private void SyncWallpaperPlayback(bool playing)
    {
        if (_syncedPlaying == playing) return;
        _syncedPlaying = playing;

        _playbackSyncCts?.Cancel();
        _playbackSyncCts = new CancellationTokenSource();
        var token = _playbackSyncCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                // 暂停保留 350ms 防抖（避开切歌瞬间闪停），恢复播放缩短到 100ms 更跟手。
                await Task.Delay(playing ? 100 : 350, token);

                // 恢复播放前立刻用更紧的容差核对一次时间轴，消掉暂停/恢复防抖带来的半拍偏差。
                if (playing) AlignWallpaperNow(State.Playback, toleranceSeconds: 0.25, "恢复播放对齐");

                await _wallpaper.SetPlayingAsync(playing, token);
                RadioLog.Info($"壁纸：{(playing ? "播放" : "暂停")}");
            }
            catch (OperationCanceledException)
            {
                // 又有新状态来了，这次作废。
            }
            catch (WallpaperException exception)
            {
                RadioLog.Warn("同步壁纸播放状态失败", exception);
            }
        });
    }

    /// <summary>
    /// 定时闭环校准：平时容差放宽到 1.0s，避免正常播放时频繁 seek 导致画面顿挫。
    /// </summary>
    private void SyncWallpaperProgress(PlaybackSnapshot playback) =>
        AlignWallpaperNow(playback, toleranceSeconds: 1.0, _manualOffsetActive ? "按记忆偏差校准" : "闭环校准");

    /// <summary>
    /// 统一时间轴对齐入口：壁纸目标 = AlignToCircle(实时音乐位置 + 有效偏移, 视频时长)。
    /// 自动模式下 10 秒内做尾部对齐，手动模式下按用户偏移跟；短片自动按片长折返循环。
    /// </summary>
    private void AlignWallpaperNow(PlaybackSnapshot playback, double toleranceSeconds, string reason)
    {
        if (_state.CurrentScene is null) return;
        if (!playback.IsPlaying || playback.DurationSeconds <= 0) return;

        // 撞上后台正在 seek 时这一拍会读不到，等下一拍再算，别当成这一首坏了。
        var wallpaperPosition = _wallpaper.ReadPositionSeconds();
        if (wallpaperPosition is null) return;

        var wallpaperDuration = _wallpaper.ReadDurationSeconds();
        if (wallpaperDuration is not > 0.5) return;

        var musicPosition = PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);
        var effectiveOffset = EffectiveOffset(playback.DurationSeconds, wallpaperDuration.Value);
        var goal = AlignToCircle(musicPosition + effectiveOffset, wallpaperDuration.Value);

        // 环形最短差值：折返到另一圈另一头时挑更近的方向纠。
        var delta = goal - wallpaperPosition.Value;
        if (delta > wallpaperDuration.Value / 2) delta -= wallpaperDuration.Value;
        if (delta < -wallpaperDuration.Value / 2) delta += wallpaperDuration.Value;

        if (Math.Abs(delta) < toleranceSeconds) return;

        if (_wallpaper.SeekSeconds(goal))
            RadioLog.Info($"壁纸：{reason} {wallpaperPosition.Value:0.0}s → {goal:0.0}s" +
                $"（偏差 {delta:+0.0;-0.0}s，偏移 {effectiveOffset:+0.0;-0.0}s）");
    }

    /// <summary>
    /// 自动模式下的基准偏移：视频比音频略长 10 秒以内时做尾部对齐，让画面和音乐一起收尾；
    /// 其余情况（比歌短或长得多）归零，老实按片长循环。
    /// </summary>
    private static double ComputeAutoOffset(double playbackDuration, double wallpaperDuration)
    {
        const double tailAlignWindow = 10;
        var overshoot = wallpaperDuration - playbackDuration;
        return playbackDuration > 0 && overshoot is > 0 and <= tailAlignWindow ? overshoot : 0;
    }

    private double EffectiveOffset(double playbackDuration, double wallpaperDuration) =>
        _manualOffsetActive ? _wallpaperOffset : ComputeAutoOffset(playbackDuration, wallpaperDuration);

    /// <summary>把时间点折进片长范围里，负数也能收回来。</summary>
    private static double AlignToCircle(double seconds, double duration)
    {
        var folded = seconds % duration;
        if (folded < 0) folded += duration;

        return Math.Clamp(folded, 0, Math.Max(0, duration - 0.5));
    }

    /// <summary>壁纸控制台要显示的实时数字。没有场景或读不到时长就返回 null。</summary>
    public WallpaperConsoleState? ReadWallpaperConsole()
    {
        if (_state.CurrentScene is null) return null;

        var position = _wallpaper.ReadPositionSeconds();
        var duration = _wallpaper.ReadDurationSeconds();
        if (position is null || duration is not > 0.5) return null;

        return new WallpaperConsoleState(position.Value, duration.Value, _wallpaperOffset, _manualOffsetActive);
    }

    /// <summary>
    /// 微调壁纸偏移（±0.5s）：直接改偏差值再按实时音乐位置对齐，保证 +0.5 / -0.5 严格可逆；
    /// 首次从自动模式微调时以自动基准偏移（含 10s 内尾部对齐）为起点，不会吞掉原对齐位置。
    /// </summary>
    public Task<bool> NudgeWallpaperAsync(double deltaSeconds) =>
        Task.Run(() =>
        {
            var duration = _wallpaper.ReadDurationSeconds();
            if (duration is not > 0.5) return false;

            var scene = _state.CurrentScene;
            var playback = State.Playback;
            if (scene is not null && playback.HasSession && playback.DurationSeconds > 0)
            {
                var nextOffset = EffectiveOffset(playback.DurationSeconds, duration.Value) + deltaSeconds;
                var musicPosition = PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);
                var goal = AlignToCircle(musicPosition + nextOffset, duration.Value);
                if (!_wallpaper.SeekSeconds(goal)) return false;

                SaveManualOffset(scene.ResourcePath, nextOffset, goal);
                return true;
            }

            // 没在播歌时只挪画面，不记偏差。
            var position = _wallpaper.ReadPositionSeconds();
            if (position is null) return false;

            var fallbackGoal = Math.Clamp(position.Value + deltaSeconds, 0, Math.Max(0, duration.Value - 0.5));
            return _wallpaper.SeekSeconds(fallbackGoal);
        });

    /// <summary>壁纸跳到某个时间点，滑块松手时用。</summary>
    public async Task<bool> SeekWallpaperToAsync(double positionSeconds)
    {
        var duration = _wallpaper.ReadDurationSeconds();
        if (duration is not > 0.5) return false;

        return await MoveWallpaperAsync(positionSeconds, duration.Value);
    }

    // seek 在碎片 MP4 上要跟解码器纠缠几百毫秒，放后台跑，不许堵界面线程。
    private Task<bool> MoveWallpaperAsync(double positionSeconds, double duration) =>
        Task.Run(() => MoveWallpaper(positionSeconds, duration));

    /// <summary>
    /// 挪完就把偏差记下来：目标位置减实时估算的音乐位置。没歌在放就算不出偏差，只挪不记。
    /// </summary>
    private bool MoveWallpaper(double positionSeconds, double duration)
    {
        var goal = Math.Clamp(positionSeconds, 0, Math.Max(0, duration - 0.5));
        if (!_wallpaper.SeekSeconds(goal)) return false;

        var scene = _state.CurrentScene;
        var playback = State.Playback;
        if (scene is null || !playback.HasSession || playback.DurationSeconds <= 0) return true;

        var musicPosition = PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);
        SaveManualOffset(scene.ResourcePath, goal - musicPosition, goal);
        return true;
    }

    private void SaveManualOffset(string resourcePath, double offsetSeconds, double goalSeconds)
    {
        _wallpaperOffset = offsetSeconds;
        _manualOffsetActive = true;

        _store.SaveWallpaperOffset(new WallpaperOffset(
            OffsetKeyFor(resourcePath),
            BvIdOf(resourcePath),
            resourcePath,
            _wallpaperOffset,
            DateTimeOffset.Now));

        RadioLog.Info($"壁纸：手动挪到 {goalSeconds:0.0}s，偏差 {_wallpaperOffset:+0.0;-0.0}s 已记住，这条视频以后按它校准");
    }

    /// <summary>清除当前视频的手动偏差记忆，恢复按自动策略（含 10s 内尾部对齐）同步。</summary>
    public async Task<bool> ResetWallpaperOffsetAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var scene = _state.CurrentScene;
            if (scene is null) return false;

            _manualOffsetActive = false;
            _wallpaperOffset = 0;
            _store.DeleteWallpaperOffset(OffsetKeyFor(scene.ResourcePath));

            var duration = _wallpaper.ReadDurationSeconds();
            var playback = State.Playback;
            if (duration is > 0.5 && playback.HasSession)
            {
                var musicPosition = PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);
                var autoOffset = ComputeAutoOffset(playback.DurationSeconds, duration.Value);
                var goal = AlignToCircle(musicPosition + autoOffset, duration.Value);
                _wallpaper.SeekSeconds(goal);
            }

            RadioLog.Info("壁纸：已清除手动偏差，恢复自动同步");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>B 站下载的文件名是 {BV号}-{cid}.mp4，拿 BV 号当键；别的文件用路径。</summary>
    private static string OffsetKeyFor(string resourcePath)
    {
        var name = Path.GetFileNameWithoutExtension(resourcePath);
        var dash = name.IndexOf('-');

        if (name.StartsWith("BV", StringComparison.OrdinalIgnoreCase) && dash > 2)
            return name[..dash];

        return resourcePath.ToLowerInvariant();
    }

    private static string BvIdOf(string resourcePath)
    {
        var key = OffsetKeyFor(resourcePath);
        return key.StartsWith("BV", StringComparison.OrdinalIgnoreCase) ? key : string.Empty;
    }

    private void PumpProgress()
    {
        if (!_settings.Current.UsePlaybackSupplement) return;

        var snapshot = State;
        var playback = snapshot.Playback;
        if (!playback.HasSession) return;

        var supplement = _supplements.FirstOrDefault(item => item.Matches(playback.SourceId));
        if (supplement is null) return;

        var progress = supplement.TryRead(playback);
        if (progress is null || progress.DurationSeconds <= 0) return;

        // 读内存要几十毫秒，期间可能已经切歌：重新确认一次再写，别把上一首的进度盖到新歌上。
        var current = State;
        if (!string.Equals(current.Playback.Title, playback.Title, StringComparison.Ordinal)) return;

        var normalizedCoverUrl = NormalizeHdCoverUrl(progress.CoverUrl);
        byte[]? cachedHdCover = null;
        if (_settings.Current.EnhanceCoverArtwork && !string.IsNullOrWhiteSpace(normalizedCoverUrl))
        {
            _hdCoverCache.TryGetValue(normalizedCoverUrl, out cachedHdCover);
        }

        var updatedPlayback = current.Playback with
        {
            PositionSeconds = Math.Clamp(progress.PositionSeconds, 0, progress.DurationSeconds),
            DurationSeconds = progress.DurationSeconds,
            TimelineUpdatedAt = DateTimeOffset.Now,
            CanonicalTitle = progress.CanonicalTitle,
            CanonicalArtist = progress.CanonicalArtist,
            CanonicalAlbum = progress.CanonicalAlbum,
            NetEaseSongId = progress.NetEaseSongId ?? current.Playback.NetEaseSongId,
            CoverUrl = normalizedCoverUrl ?? current.Playback.CoverUrl,
            Artwork = cachedHdCover ?? current.Playback.Artwork
        };

        var coverUpgraded = cachedHdCover is not null && !ReferenceEquals(current.Playback.Artwork, cachedHdCover);
        var nextState = current with { Playback = updatedPlayback };
        Volatile.Write(ref _state, nextState);

        if (coverUpgraded)
        {
            StateChanged?.Invoke(this, nextState);
        }
        else if (_settings.Current.EnhanceCoverArtwork &&
                 !string.IsNullOrWhiteSpace(normalizedCoverUrl) &&
                 cachedHdCover is null &&
                 !string.Equals(_fetchingCoverUrl, normalizedCoverUrl, StringComparison.Ordinal))
        {
            _fetchingCoverUrl = normalizedCoverUrl;
            _ = FetchHdCoverAsync(playback.Title, normalizedCoverUrl);
        }
    }

    private static string? NormalizeHdCoverUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed[7..];
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        // 网易云原图常达数 MB，拼 ?param=800y800 兼顾 800×800 高清画质与百毫秒级加载速度。
        if (trimmed.Contains("music.126.net", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("param=", StringComparison.OrdinalIgnoreCase))
        {
            var sep = trimmed.Contains('?') ? '&' : '?';
            return $"{trimmed}{sep}param=800y800";
        }

        return trimmed;
    }

    private async Task FetchHdCoverAsync(string expectedTitle, string url)
    {
        try
        {
            var bytes = await CoverHttp.GetByteArrayAsync(url, _lifetime.Token);
            if (bytes.Length < 1024) return;

            if (_hdCoverCache.Count >= 16) _hdCoverCache.Clear();
            _hdCoverCache[url] = bytes;

            var current = State;
            if (!_settings.Current.EnhanceCoverArtwork) return;
            if (!current.Playback.HasSession || !string.Equals(current.Playback.Title, expectedTitle, StringComparison.Ordinal))
                return;

            var nextState = current with
            {
                Playback = current.Playback with { Artwork = bytes, CoverUrl = url }
            };
            Volatile.Write(ref _state, nextState);
            StateChanged?.Invoke(this, nextState);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RadioLog.Info($"高清封面拉取失败，保留 SMTC 封面：{ex.Message}");
        }
        finally
        {
            if (string.Equals(_fetchingCoverUrl, url, StringComparison.Ordinal))
                _fetchingCoverUrl = null;
        }
    }

    /// <summary>手动触发一次识别。</summary>
    public Task RefreshAsync() => RequestRefresh();

    /// <summary>卸 libmpv 之前先松开 DLL，不然文件一直被进程占着删不掉。</summary>
    public void ReleaseWallpaperBackend()
    {
        (_wallpaper as IDisposable)?.Dispose();
        _wallpaper = CreateWallpaper(_settings.Current);
    }

    /// <summary>装了或卸了 libmpv 之后重建后端。装完直接能用，不用重启。</summary>
    public void RefreshWallpaperBackend()
    {
        (_wallpaper as IDisposable)?.Dispose();
        _wallpaper = CreateWallpaper(_settings.Current);

        RequestRefresh();
    }

    /// <summary>
    /// 换壁纸并更新状态。返回 null 表示成功，否则是给用户看的错误消息。
    /// 手动切换不计冷却，但会重置冷却起点，避免紧接着又自动切走。
    /// </summary>
    private double _previewLastPos = -1;

    /// <summary>手动桌面预览的视频播完一遍后自动退出预览恢复桌面（静态图片不自动退出）。</summary>
    private void CheckPreviewFinished()
    {
        if (!_manualOverride) return;
        var scene = _state.CurrentScene;
        if (scene is null || scene.ResourceType != SceneResourceType.Video) return;

        var pos = _wallpaper.ReadPositionSeconds();
        var dur = _wallpaper.ReadDurationSeconds();
        if (pos is not double p || dur is not double d || d <= 1.0) return;

        var reachedEnd = p >= d - 0.35 || (_previewLastPos > d - 2.0 && p < 1.0);
        if (reachedEnd)
        {
            _manualOverride = false;
            _previewLastPos = -1;
            _ = ExitScenePreviewAsync();
            return;
        }

        _previewLastPos = p;
    }

    public async Task<string?> ApplySceneAsync(int sceneId)
    {
        var scene = _store.GetScene(sceneId);
        if (scene is null) return "场景不存在";

        var (success, error) = await SwitchWallpaperAsync($"{scene.WorkName} / {scene.Name}", scene.ResourcePath);

        if (!success)
        {
            Publish(_state with { WallpaperError = error, UpdatedAt = DateTimeOffset.Now });
            return error;
        }

        Publish(_state with
        {
            CurrentScene = scene,
            WallpaperError = null,
            DecisionReason = $"已手动切换到「{scene.Name}」",
            UpdatedAt = DateTimeOffset.Now
        });

        // 手动贴上去的场景别让下一拍调度顺手关掉，等播完或切歌再交还给自动调度。
        _previewLastPos = -1;
        _manualOverride = true;

        return null;
    }

    /// <summary>退出场景库手动桌面预览，关闭当前壁纸并交还给自动调度。</summary>
    public async Task ExitScenePreviewAsync()
    {
        _manualOverride = false;
        _previewLastPos = -1;
        _syncedPlaying = null;
        await _wallpaper.CloseAsync();

        Publish(_state with
        {
            CurrentScene = null,
            WallpaperError = null,
            DecisionReason = "已退出桌面预览",
            UpdatedAt = DateTimeOffset.Now
        });
    }

    /// <summary>
    /// 真正去动壁纸：调后端、记耗时、更新冷却起点。
    /// 手动「应用到桌面」和自动调度两条路都走这里，区别只在于拿到结果之后各自怎么更新状态。
    /// </summary>
    private async Task<(bool Success, string? Error)> SwitchWallpaperAsync(string sceneTitle, string resourcePath)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await _wallpaper.SetSceneAsync(resourcePath);
            _lastSwitchAt = DateTimeOffset.Now;

            // 新场景是新开的 mpv，上一次同步过的播放状态不作数，逼它下一拍重新发一次。
            _syncedPlaying = null;

            LoadWallpaperOffset(resourcePath);

            RadioLog.Info($"壁纸：已切到「{sceneTitle}」，耗时 {stopwatch.ElapsedMilliseconds} ms");

            // 资源用上了：记下摆上桌面的时刻，下载目录清理靠它判"三天没播放"。
            _store.TouchResourcePlayed(resourcePath);
            return (true, null);
        }
        catch (WallpaperException exception)
        {
            RadioLog.Warn($"壁纸：切到「{sceneTitle}」失败，耗时 {stopwatch.ElapsedMilliseconds} ms", exception);
            return (false, exception.Message);
        }
    }

    /// <summary>这条视频以前手动调过就把偏差捡回来；没有就按自动同步走。</summary>
    private void LoadWallpaperOffset(string resourcePath)
    {
        var memory = _store.GetWallpaperOffset(OffsetKeyFor(resourcePath));

        _wallpaperOffset = memory?.OffsetSeconds ?? 0;
        _manualOffsetActive = memory is not null;

        if (memory is not null)
            RadioLog.Info($"壁纸：这条视频有记忆偏差 {_wallpaperOffset:+0.0;-0.0}s，按它校准，不走自动策略");
    }

    /// <summary>关掉当前壁纸场景，桌面恢复成系统壁纸。切歌后新歌没匹配到场景时收尾。</summary>
    private async Task CloseWallpaperAsync()
    {
        try
        {
            await _wallpaper.CloseAsync();
            RadioLog.Info("壁纸：已关闭场景");
        }
        catch (WallpaperException exception)
        {
            RadioLog.Warn("关闭壁纸场景失败", exception);
        }
    }

    /// <summary>
    /// 给当前这首歌直接配一张壁纸：自动找作品、建场景、把这首挂上去，然后立刻切过去。
    ///
    /// 界面只让用户选一个文件，"作品—场景—歌曲"这三层在这里补齐。返回落在哪个作品下，界面拿去显示。
    /// </summary>
    public async Task<string> AssignWallpaperToCurrentTrackAsync(string resourcePath, SceneResourceType type)
    {
        if (_currentTrack is null) throw new WallpaperException("当前没有正在播放的歌曲");

        var work = _match.Work ?? EnsureWorkForTrack(_currentTrack);

        // 作品下的第一个场景当默认，同作品其他歌也能用；后面再配的就是这首歌专属。
        var isDefault = _store.GetDefaultScene(work.Id) is null;
        var sceneId = _store.CreateScene(work.Id, _currentTrack.Title, resourcePath, type, isDefault);
        _store.SetSceneTracks(sceneId, [_currentTrack.Id]);

        // 之前没认出来过，就把这次选择当成手动关联，下次直接命中不用再猜。
        if (!_match.Matched)
        {
            _store.LinkTrackToWork(_currentTrack.Id, work.Id, 1.0, manual: true);
            _match = new MatchResult(work, 1.0, MatchKind.Manual);
        }

        var error = await ApplySceneAsync(sceneId);
        if (error is not null) throw new WallpaperException(error);

        // 让界面把识别结果和当前场景重新拿一遍。
        await RequestRefresh(force: true);

        RadioLog.Info($"一键配壁纸：{_currentTrack.Title} → {work.Name} / {_currentTrack.Title}");
        return work.Name;
    }

    /// <summary>
    /// 认不出作品时，拿专辑名兜一个；专辑也空就用歌名。
    /// 同专辑的几首歌会自己落进同一个"作品"，场景能复用，不用用户手动建。
    /// </summary>
    private Work EnsureWorkForTrack(LibraryTrack track)
    {
        var album = (track.Album ?? string.Empty).Trim();
        var name = album.Length > 0 ? album : track.Title;

        var key = SongTitleNormalizer.Key(name);
        var existing = _store.GetWorks().FirstOrDefault(work => SongTitleNormalizer.Key(work.Name) == key);
        if (existing is not null) return existing;

        var workId = _store.CreateWork(name, string.Empty, []);
        return _store.GetWork(workId) ?? throw new WallpaperException($"建不成作品「{name}」");
    }

    /// <summary>把当前这首歌手动挂到某个作品上，置信度按 1 算。</summary>
    public void LinkCurrentTrackToWork(int workId)
    {
        if (_currentTrack is null) return;

        var work = _store.GetWork(workId);
        if (work is null) return;

        _store.LinkTrackToWork(_currentTrack.Id, workId, 1.0, manual: true);
        _match = new MatchResult(work, 1.0, MatchKind.Manual);
        RadioLog.Info($"手动关联：{_currentTrack.Title} → {work.Name}");

        // 关联变了，场景要重新判断，所以强制走一次完整刷新。
        RequestRefresh(force: true);
    }

    /// <summary>解除当前歌曲的作品关联。</summary>
    public void UnlinkCurrentTrack()
    {
        if (_currentTrack is null) return;

        _store.UnlinkTrack(_currentTrack.Id);
        _match = MatchResult.Unmatched;
        RadioLog.Info($"解除关联：{_currentTrack.Title}");
        RequestRefresh(force: true);
    }

    /// <summary>保存设置；换了显示器就重建后端。</summary>
    /// <summary>
    /// 预览播放器单独记一份音量、静音和倍速，下次打开选片窗口还照这个来。
    /// 只改这三个字段就落盘，不走 UpdateSettings，免得牵动壁纸后端的重载逻辑。
    /// </summary>
    public void SavePreviewAudio(double volume, bool muted, double speed)
    {
        var settings = Settings;

        if (Math.Abs(settings.PreviewVolume - volume) < 0.01
            && settings.PreviewMuted == muted
            && Math.Abs(settings.PreviewSpeed - speed) < 0.001)
        {
            return;
        }

        settings.PreviewVolume = Math.Clamp(volume, 0, 100);
        settings.PreviewMuted = muted;
        settings.PreviewSpeed = speed;

        _settings.Save(settings);
    }

    /// <summary>
    /// 插件自己改了设置（频谱上点锁定、右键关背景框这类），内存值已经写进去，
    /// 这里只负责落盘，不走 UpdateSettings 免得牵动壁纸后端。
    /// </summary>
    public void SavePluginSettings() => _settings.Save(Settings);

    public void UpdateSettings(RadioSettings settings)
    {        var old = _settings.Current;
        var backendChanged = settings.WallpaperMonitor != old.WallpaperMonitor;

        var qualityChanged =
            settings.EnableVsr != old.EnableVsr ||
            settings.EnableIntelVsr != old.EnableIntelVsr ||
            settings.EnableRtxHdr != old.EnableRtxHdr ||
            settings.EnableNis != old.EnableNis ||
            settings.EnableDeband != old.EnableDeband;
        var browserFilterChanged = settings.IgnoreBrowserSmtc != old.IgnoreBrowserSmtc;

        _settings.Save(settings);

        if (browserFilterChanged)
        {
            _monitor.IgnoreBrowserSessions = settings.IgnoreBrowserSmtc;
            _monitor.Refresh();
        }

        if (backendChanged)
        {
            (_wallpaper as IDisposable)?.Dispose();
            _wallpaper = CreateWallpaper(settings);

            // 新后端上什么都没贴，桌面现在是空的。场景记成空的，
            // 调度那边「已经在用这个场景」的短路才不会成立，下一拍会重新贴上去。
            _state = _state with { CurrentScene = null };
        }
        else if (qualityChanged && _wallpaper is MpvWallpaperProvider mpv)
        {
            mpv.UpdateQuality(MpvQualityOptions.FromSettings(settings));
            if (_state.CurrentScene is { } activeScene)
            {
                RadioLog.Info("壁纸画质设置已更新，正在重新应用当前壁纸");
                _ = ApplySceneAsync(activeScene.Id);
            }
            else
            {
                RadioLog.Info("壁纸画质设置已更新，下次切场景生效");
            }
        }

        if (!settings.PauseOnFullscreen && _pausedByFullscreen)
        {
            _pausedByFullscreen = false;
            if (_state.CurrentScene is not null)
                SyncWallpaperPlayback(EffectiveWallpaperShouldPlay());
        }

        Publish(_state with { UpdatedAt = DateTimeOffset.Now });
        RequestRefresh(force: true);
    }

    /// <summary>从播放器快照生成曲目身份，标题和歌手都过一遍清洗。</summary>
    private static TrackIdentity BuildIdentity(PlaybackSnapshot playback) => new(
        playback.Title,
        playback.Artist,
        playback.Album,
        playback.SourceId,
        playback.SourceName,
        SongTitleNormalizer.Key(playback.Title),
        SongTitleNormalizer.ArtistKey(playback.Artist));

    /// <summary>
    /// 请求刷新。连续来多个事件时合并成一轮，避免切歌瞬间排队切好几次壁纸。
    /// </summary>
    private Task RequestRefresh(bool force = false)
    {
        if (_disposed) return Task.CompletedTask;
        if (!_monitoring && !force) return Task.CompletedTask;

        Interlocked.Increment(ref _pendingRefresh);
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return Task.CompletedTask;

        return Task.Run(async () =>
        {
            try
            {
                while (Interlocked.Exchange(ref _pendingRefresh, 0) > 0 && !_disposed)
                {
                    await RefreshOnceAsync();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        });
    }

    private async Task RefreshOnceAsync()
    {
        await _gate.WaitAsync();
        try
        {
            PlaybackSnapshot playback;
            try
            {
                playback = await _monitor.ReadAsync().WaitAsync(MediaReadTimeout);
            }
            catch (TimeoutException)
            {
                RadioLog.Warn("读取媒体会话超时，这一轮跳过");
                return;
            }

            if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title))
            {
                await PublishDisconnectedAsync();
                return;
            }

            // 切歌首拍即尝试读取一次内存补充信息，确保网易云 songId（直拉歌词）与高清封面 URL 第一时间就绪。
            if (_settings.Current.UsePlaybackSupplement &&
                _supplements.FirstOrDefault(item => item.Matches(playback.SourceId)) is { } initSupplement &&
                initSupplement.TryRead(playback) is { } initProgress)
            {
                var normalizedCoverUrl = NormalizeHdCoverUrl(initProgress.CoverUrl);
                byte[]? cachedHdCover = null;
                if (_settings.Current.EnhanceCoverArtwork && !string.IsNullOrWhiteSpace(normalizedCoverUrl))
                    _hdCoverCache.TryGetValue(normalizedCoverUrl, out cachedHdCover);

                playback = playback with
                {
                    PositionSeconds = initProgress.DurationSeconds > 0
                        ? Math.Clamp(initProgress.PositionSeconds, 0, initProgress.DurationSeconds)
                        : playback.PositionSeconds,
                    DurationSeconds = initProgress.DurationSeconds > 0
                        ? initProgress.DurationSeconds
                        : playback.DurationSeconds,
                    CanonicalTitle = initProgress.CanonicalTitle ?? playback.CanonicalTitle,
                    CanonicalArtist = initProgress.CanonicalArtist ?? playback.CanonicalArtist,
                    CanonicalAlbum = initProgress.CanonicalAlbum ?? playback.CanonicalAlbum,
                    NetEaseSongId = initProgress.NetEaseSongId ?? playback.NetEaseSongId,
                    CoverUrl = normalizedCoverUrl ?? playback.CoverUrl,
                    Artwork = cachedHdCover ?? playback.Artwork
                };

                if (_settings.Current.EnhanceCoverArtwork &&
                    !string.IsNullOrWhiteSpace(normalizedCoverUrl) &&
                    cachedHdCover is null &&
                    !string.Equals(_fetchingCoverUrl, normalizedCoverUrl, StringComparison.Ordinal))
                {
                    _fetchingCoverUrl = normalizedCoverUrl;
                    _ = FetchHdCoverAsync(playback.Title, normalizedCoverUrl);
                }
            }

            var identity = BuildIdentity(playback);
            var trackChanged = !identity.SameAs(_state.Track);

            // 音乐播/停，壁纸跟着播/停。只在自己有场景时同步。
            if (_state.CurrentScene is not null) SyncWallpaperPlayback(EffectiveWallpaperShouldPlay(playback.IsPlaying));

            if (trackChanged)
            {
                _manualOverride = false;
                RadioLog.Info($"播放：{Describe(identity)}");

                _currentTrack = _store.EnsureTrack(identity);
                _match = _matcher.Match(identity);

                RadioLog.Info(_match.Matched
                    ? $"识别：{_match.Work!.Name}（{DescribeKind(_match.Kind)}，置信度 {_match.Confidence:P0}）"
                    : "识别：曲库里没有这首，按普通音乐处理");

                // 手动关联的结果不覆盖；只有达到置信度阈值的自动匹配才落库，防止低置信度同名歌串台污染作品库。
                if (_match.Matched && _match.Kind != MatchKind.Manual && _match.Confidence >= _settings.Current.ConfidenceThreshold)
                {
                    _store.LinkTrackToWork(_currentTrack.Id, _match.Work!.Id, _match.Confidence, manual: false);
                }
            }

            var decision = _dispatcher.Decide(new SceneRequest(
                _currentTrack!.Id,
                _match,
                _state.CurrentScene,
                playback.IsPlaying,
                _settings.Current.AutoSwitchEnabled,
                _settings.Current.ConfidenceThreshold,
                TimeSpan.FromSeconds(Math.Max(0, _settings.Current.CooldownSeconds)),
                _lastSwitchAt));

            if (!string.Equals(decision.Reason, _lastDecisionReason, StringComparison.Ordinal))
            {
                _lastDecisionReason = decision.Reason;
                RadioLog.Info($"调度：{decision.Reason}");
            }

            var currentScene = _state.CurrentScene;
            string? wallpaperError = null;

            // 当前这首歌没有任何可用场景：关掉壁纸，桌面恢复系统壁纸。
            // 不绑在 trackChanged 上 —— 切歌那一拍播放状态常常还在抖，
            // 调度给出的往往是"当前没有播放"，等它稳定下来 trackChanged 已经是 false，关闭就永远轮不到。
            // 关完把场景置空，后面几拍自然不会再关。
            if (decision.ShouldClose && currentScene is not null && !_manualOverride)
            {
                await CloseWallpaperAsync();
                currentScene = null;
            }
            else if (decision.ShouldSwitch && decision.Target is not null)
            {
                var (success, error) = await SwitchWallpaperAsync(
                    $"{decision.Target.WorkName} / {decision.Target.Name}", decision.Target.ResourcePath);

                if (success) currentScene = decision.Target;
                else wallpaperError = $"{decision.Target.Name}：{error}";
            }

            // 播放历史只记真正生效的场景，切失败的那一个不算。
            if (trackChanged) _store.RecordPlay(_currentTrack.Id, _match.Work?.Id, currentScene?.Id);

            Publish(new RadioState(
                playback,
                identity,
                _currentTrack.Id,
                _match,
                currentScene,
                decision.Target,
                decision.Reason,
                wallpaperError,
                DateTimeOffset.Now));
        }
        catch (Exception exception)
        {
            RadioLog.Error("刷新媒体状态时出错", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>没有媒体会话：自动跟播产生的壁纸随之关闭恢复系统桌面；场景库手动预览则保留到用户点退出。</summary>
    private async Task PublishDisconnectedAsync()
    {
        if (State.Playback.HasSession)
        {
            RadioLog.Info($"播放：{State.Playback.SourceName} 的会话结束了");
            _lastDecisionReason = string.Empty;
        }

        _currentTrack = null;
        _match = MatchResult.Unmatched;

        var currentScene = _state.CurrentScene;
        if (currentScene is not null && !_manualOverride && _settings.Current.AutoSwitchEnabled)
        {
            await CloseWallpaperAsync();
            currentScene = null;
            _syncedPlaying = null;
        }

        var reason = _monitoring ? "当前没有正在播放的媒体" : "尚未开始监听";
        Publish(new RadioState(
            PlaybackSnapshot.None,
            null,
            null,
            MatchResult.Unmatched,
            currentScene,
            null,
            reason,
            null,
            DateTimeOffset.Now));
    }

    private static string Describe(TrackIdentity track)
    {
        var parts = new[] { track.Title, track.Artist, track.SourceName }
            .Where(part => !string.IsNullOrWhiteSpace(part));
        return string.Join(" · ", parts);
    }

    private static string DescribeKind(MatchKind kind) => kind switch
    {
        MatchKind.Manual => "手动关联",
        MatchKind.Exact => "曲库命中",
        MatchKind.Alias => "别名命中",
        _ => "未识别"
    };

    private void Publish(RadioState state)
    {
        Volatile.Write(ref _state, state);
        StateChanged?.Invoke(this, state);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _lifetime.Cancel();
        _monitor.Dispose();

        (_wallpaper as IDisposable)?.Dispose();

        foreach (var supplement in _supplements) (supplement as IDisposable)?.Dispose();

        _lifetime.Dispose();
        _gate.Dispose();
    }
}
