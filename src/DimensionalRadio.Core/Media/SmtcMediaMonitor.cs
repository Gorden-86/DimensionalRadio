using System.IO;
using DimensionalRadio.Core.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;
using WindowsMediaController;

namespace DimensionalRadio.Core.Media;

/// <summary>
/// 系统媒体会话监听。
///
/// 底层使用 Dubya.WindowsMediaController 管理 SMTC 会话与事件订阅，
/// 这里只做三件事：挑出当前该看的会话、把属性读成自己的模型、把"可能有变化"通知出去。
/// 没有自己写 WinRT 封装。
///
/// 读会话必须容忍失败：播放器随时可能退出，COM 对象随时可能失效。
/// </summary>
public sealed class SmtcMediaMonitor : IDisposable
{
    private readonly MediaManager _manager = new();
    private readonly object _artworkLock = new();
    private byte[]? _lastArtworkBytes;
    private string _lastTrackKey = string.Empty;
    private CancellationTokenSource? _staleArtworkProbeCts;
    private bool _started;
    private bool _disposed;

    private static readonly string[] BrowserTokens =
    [
        "chrome", "msedge", "edge", "firefox", "brave", "opera", "vivaldi", "arc",
        "360chrome", "360se", "qqbrowser", "quark", "centbrowser", "sogouexplorer",
        "liebao", "ucbrowser", "zen", "floorp", "waterfox", "chromium", "yandex", "tor"
    ];

    /// <summary>是否过滤掉浏览器的 SMTC 会话。</summary>
    public bool IgnoreBrowserSessions { get; set; } = true;

    /// <summary>会话开、关、切歌、播放状态变化都会触发。事件在 WinRT 线程上，订阅方自己封送。</summary>
    public event EventHandler? Changed;

    /// <summary>过滤条件变化时手动触发一次重新选会话。</summary>
    public void Refresh() => Raise();

    public void Start()
    {
        if (_started || _disposed) return;

        _manager.OnAnySessionOpened += OnSessionChanged;
        _manager.OnAnySessionClosed += OnSessionChanged;
        _manager.OnFocusedSessionChanged += OnSessionChanged;
        _manager.OnAnyMediaPropertyChanged += (_, _) => Raise();
        _manager.OnAnyPlaybackStateChanged += (_, _) => Raise();
        _manager.Start();
        _started = true;

        // MediaManager.Start 内部异步枚举已存在的 SMTC 会话，启动后补探两次确保正在播的歌立刻被认出来。
        _ = Task.Run(async () =>
        {
            await Task.Delay(350);
            Raise();
            await Task.Delay(900);
            Raise();
        });
    }

    /// <summary>系统里当前是否存在任何可用的 SMTC 会话（供运行时在冷启动未命中时补刷）。</summary>
    public bool HasAnySession() => _started && !_disposed && SelectSession() is not null;

    /// <summary>
    /// 只读时间轴，不解码封面、不读属性 —— 供界面定期校准进度用。
    ///
    /// 播放器报的时间轴才是真值，界面那边的插值只是补平滑。暂停、拖动、恢复播放这些动作
    /// 靠插值算不准，隔一两秒拿这个真值纠一次，漂移就不会累积。
    /// </summary>
    public (double Position, double Duration, DateTimeOffset ReportedAt)? ReadTimeline()
    {
        if (!_started || _disposed) return null;

        var control = SelectSession()?.ControlSession;
        if (control is null) return null;

        try
        {
            var timeline = control.GetTimelineProperties();
            var start = timeline.StartTime;
            var rawDuration = Math.Max(0, (timeline.EndTime - start).TotalSeconds);
            var rawPosition = Math.Max(0, (timeline.Position - start).TotalSeconds);
            var duration = PlaybackClock.SanitizeDuration(rawDuration, rawPosition);
            if (duration <= 0) return null;

            var position = Math.Clamp(rawPosition, 0, duration);
            return (position, duration, timeline.LastUpdatedTime);
        }
        catch
        {
            // 会话正在关闭之类的情况，这一轮拿不到就算了，下一轮再试。
            return null;
        }
    }

    /// <summary>向当前选中的 SMTC 会话发播控指令：播放/暂停、切歌或定位进度。</summary>
    public async Task<bool> TryPlayPauseAsync() => await SendAsync(c => c.TryTogglePlayPauseAsync().AsTask());

    public async Task<bool> TryPreviousAsync() => await SendAsync(c => c.TrySkipPreviousAsync().AsTask());

    public async Task<bool> TryNextAsync() => await SendAsync(c => c.TrySkipNextAsync().AsTask());

    public async Task<bool> TrySeekAsync(double seconds) => await SendAsync(c =>
    {
        var start = c.GetTimelineProperties().StartTime;
        var target = start + TimeSpan.FromSeconds(Math.Max(0, seconds));
        return c.TryChangePlaybackPositionAsync(target.Ticks).AsTask();
    });

    private async Task<bool> SendAsync(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> action)
    {
        if (!_started || _disposed) return false;

        var control = SelectSession()?.ControlSession;
        if (control is null) return false;

        try
        {
            var ok = await action(control);
            if (ok) Raise();
            return ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取当前会话的快照。没有会话就返回 <see cref="PlaybackSnapshot.None"/>。</summary>
    public async Task<PlaybackSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!_started || _disposed) return PlaybackSnapshot.None;

        var session = SelectSession();
        var control = session?.ControlSession;
        if (session is null || control is null) return PlaybackSnapshot.None;

        try
        {
            var properties = await control.TryGetMediaPropertiesAsync();
            if (properties is null) return PlaybackSnapshot.None;

            var playback = control.GetPlaybackInfo();
            var timeline = control.GetTimelineProperties();
            var sourceId = control.SourceAppUserModelId ?? session.Id ?? string.Empty;

            // 有的播放器把起点设成非零（直播、切片），位置要减掉起点才是"从头算起"。
            var start = timeline.StartTime;
            var duration = Math.Max(0, (timeline.EndTime - start).TotalSeconds);
            var position = Math.Max(0, (timeline.Position - start).TotalSeconds);

            // 位置超过时长说明播放器把时长报错了，按未知处理，别拿 0:19 去夹播放位置。
            duration = PlaybackClock.SanitizeDuration(duration, position);

            return new PlaybackSnapshot
            {
                HasSession = true,
                IsPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                Title = properties.Title ?? string.Empty,
                Artist = properties.Artist ?? string.Empty,
                Album = properties.AlbumTitle ?? string.Empty,
                SourceId = sourceId,
                SourceName = DescribeSource(sourceId),
                Artwork = await ReadArtworkAsync(sourceId, properties.Title, properties.Artist, properties.Thumbnail, cancellationToken),
                PositionSeconds = duration > 0 ? Math.Min(position, duration) : position,
                DurationSeconds = duration,
                TimelineUpdatedAt = timeline.LastUpdatedTime
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // 播放器刚好退出、或 COM 对象已失效：当作没有会话，下一轮事件会重新读。
            return PlaybackSnapshot.None;
        }
    }

    /// <summary>
    /// 多播放器同时开着时，优先正在播的那个；都在播或都停着就看系统聚焦的是谁，最后退回任意一个。
    /// </summary>
    private MediaManager.MediaSession? SelectSession()
    {
        var sessions = _manager.CurrentMediaSessions.Values
            .Where(session => session.ControlSession is not null)
            .Where(session => !IgnoreBrowserSessions || !IsBrowserSession(session))
            .ToArray();

        if (sessions.Length == 0) return null;
        if (sessions.Length == 1) return sessions[0];

        foreach (var session in sessions)
        {
            try
            {
                if (session.ControlSession!.GetPlaybackInfo().PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    return session;
                }
            }
            catch
            {
                // 单个会话读失败不影响继续挑别的。
            }
        }

        return sessions[0];
    }

    private static bool IsBrowserSession(MediaManager.MediaSession session)
    {
        string? sourceId = null;
        try
        {
            sourceId = session.ControlSession?.SourceAppUserModelId;
        }
        catch
        {
        }

        var id = $"{sourceId} {session.Id}";
        if (string.IsNullOrWhiteSpace(id)) return false;

        foreach (var token in BrowserTokens)
        {
            if (id.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private async Task<byte[]?> ReadArtworkAsync(
        string sourceId,
        string? title,
        string? artist,
        IRandomAccessStreamReference? thumbnail,
        CancellationToken cancellationToken)
    {
        var key = $"{sourceId}\u0001{title}\u0001{artist}";

        if (thumbnail is null)
        {
            lock (_artworkLock)
            {
                if (!string.Equals(key, _lastTrackKey, StringComparison.Ordinal))
                {
                    _lastTrackKey = key;
                    _lastArtworkBytes = null;
                    CancelStaleArtworkProbeLocked();
                }
            }
            return null;
        }

        // 每次事件都实时读 SMTC Thumbnail，绝不按歌名把首次读到的旧图锁死进缓存：
        // 网易云等播放器切歌瞬间会先改歌名再异步下载新封面，首次事件里的 Thumbnail 往往仍是上一首的封面。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var winrtStream = await thumbnail.OpenReadAsync().AsTask(cancellationToken);
                using var netStream = winrtStream.AsStreamForRead();
                using var buffer = new MemoryStream(winrtStream.Size is > 0 and <= 16 * 1024 * 1024 ? (int)winrtStream.Size : 0);
                await netStream.CopyToAsync(buffer, cancellationToken);

                var bytes = buffer.ToArray();
                if (LooksLikeCompleteImage(bytes))
                {
                    return CommitArtworkBytes(key, bytes);
                }

                // 播放器刚切歌时封面可能还在落盘，半截流不采用，稍等重读。
                if (attempt < 2)
                {
                    await Task.Delay(attempt == 0 ? 180 : 320, cancellationToken);
                    continue;
                }

                return null;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (attempt < 2)
                {
                    try { await Task.Delay(attempt == 0 ? 180 : 320, cancellationToken); } catch { return null; }
                    continue;
                }
                // 封面读不到不是错误，界面显示占位图就行。
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// 对比新读到的封面字节与上一张封面：
    /// - 字节完全一致时复用旧引用（下游 ReferenceEquals 跳过重复解码）；若刚好换了新歌却仍读到上一首的图，
    ///   安排两次轻量延迟复探，防止播放器原地替换封面但不补发 MediaPropertiesChanged 事件；
    /// - 字节变化时立刻更新引用并取消复探。
    /// </summary>
    private byte[] CommitArtworkBytes(string key, byte[] bytes)
    {
        lock (_artworkLock)
        {
            var trackChanged = !string.Equals(key, _lastTrackKey, StringComparison.Ordinal);
            var sameAsLast = _lastArtworkBytes is { Length: > 0 } prev && bytes.AsSpan().SequenceEqual(prev);

            if (sameAsLast)
            {
                if (trackChanged)
                {
                    _lastTrackKey = key;
                    ScheduleStaleArtworkProbeLocked(key);
                }
                return _lastArtworkBytes!;
            }

            _lastTrackKey = key;
            _lastArtworkBytes = bytes;
            CancelStaleArtworkProbeLocked();
            return bytes;
        }
    }

    private void ScheduleStaleArtworkProbeLocked(string trackKey)
    {
        CancelStaleArtworkProbeLocked();
        var cts = new CancellationTokenSource();
        _staleArtworkProbeCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                int[] delaysMs = [450, 900];
                foreach (var delay in delaysMs)
                {
                    await Task.Delay(delay, token);
                    lock (_artworkLock)
                    {
                        if (token.IsCancellationRequested || !string.Equals(_lastTrackKey, trackKey, StringComparison.Ordinal))
                            return;
                    }
                    Raise();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void CancelStaleArtworkProbeLocked()
    {
        _staleArtworkProbeCts?.Cancel();
        _staleArtworkProbeCts?.Dispose();
        _staleArtworkProbeCts = null;
    }

    /// <summary>
    /// 粗检封面字节是否完整，拦住播放器写到一半的半截文件（常见于切歌瞬间，进了缓存就会整首歌都没图）。
    /// </summary>
    private static bool LooksLikeCompleteImage(byte[] bytes)
    {
        if (bytes.Length < 16) return false;

        // JPEG：FF D8 开头，末尾附近应有 EOI (FF D9)
        if (bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var start = Math.Max(2, bytes.Length - 32);
            for (var i = bytes.Length - 2; i >= start; i--)
            {
                if (bytes[i] == 0xFF && bytes[i + 1] == 0xD9) return true;
            }
            return false;
        }

        // PNG：89 50 4E 47 开头，末尾附近应有 IEND 块
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            var start = Math.Max(8, bytes.Length - 20);
            for (var i = bytes.Length - 4; i >= start; i--)
            {
                if (bytes[i] == 0x49 && bytes[i + 1] == 0x45 && bytes[i + 2] == 0x4E && bytes[i + 3] == 0x44)
                    return true;
            }
            return false;
        }

        // WebP：RIFF <size> WEBP
        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            var riffSize = BitConverter.ToUInt32(bytes, 4);
            return bytes.Length >= riffSize + 8;
        }

        // BMP：BM <fileSize>
        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            var bmpSize = BitConverter.ToUInt32(bytes, 2);
            return bmpSize > 0 && bytes.Length >= bmpSize;
        }

        // GIF：GIF87a / GIF89a，末尾 0x3B
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
            return bytes[^1] == 0x3B;

        return true;
    }

    /// <summary>AUMID 形如 "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"，取包名部分当显示名。</summary>
    private static string DescribeSource(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return "未知来源";

        var name = sourceId.Split('!')[0];
        var dot = name.IndexOf('.');
        if (dot > 0) name = name[..dot];

        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private void OnSessionChanged(MediaManager.MediaSession session) => Raise();

    private void Raise()
    {
        if (!_disposed) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_started)
        {
            _manager.OnAnySessionOpened -= OnSessionChanged;
            _manager.OnAnySessionClosed -= OnSessionChanged;
            _manager.OnFocusedSessionChanged -= OnSessionChanged;
            _started = false;
        }

        lock (_artworkLock)
        {
            CancelStaleArtworkProbeLocked();
            _lastArtworkBytes = null;
        }
    }
}
