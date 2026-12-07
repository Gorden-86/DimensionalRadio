using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 网易云音乐的进度补充。
///
/// 只读两样东西：播放位置和总时长。歌名、歌手、封面仍然来自 SMTC ——
/// 内存里读到的元数据只用来确认"内存里这首"就是 SMTC 报的那首，防止切歌瞬间拿错进度。
///
/// 客户端没开、版本变了、被安全软件拦住，一律当作没有补充。
/// </summary>
public sealed class NetEasePlaybackSupplement : IPlaybackSupplement, IDisposable
{
    private static readonly string[] SourceMarkers = ["cloudmusic", "netease", "163music"];
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

    private NetEase? _reader;
    private int _processId;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _disposed;

    public bool Matches(string sourceId) =>
        SourceMarkers.Any(marker => sourceId.Contains(marker, StringComparison.OrdinalIgnoreCase));

    public TrackProgress? TryRead(PlaybackSnapshot smtc)
    {
        if (_disposed || DateTimeOffset.Now < _retryAfter) return null;

        try
        {
            if (_reader is null || !_reader.Validate(_processId))
            {
                Attach();
                if (_reader is null)
                {
                    Backoff();
                    return null;
                }
            }

            var info = _reader.GetPlayerInfo(
                string.IsNullOrWhiteSpace(smtc.Title) ? null : smtc.Title,
                string.IsNullOrWhiteSpace(smtc.Artist) ? null : smtc.Artist,
                smtc.DurationSeconds > 0 ? smtc.DurationSeconds : null);

            // 元数据对不上（切歌途中、或正在放私人FM）就先不给值，等下一轮。
            if (info is not { } player) return null;

            // 元数据已经过 GetPlayerInfo 的曲目校验（标题对得上 SMTC），可以放心当干净值用。
            // 空字符串当没有：playingList 里偶尔有缺名字的条目。
            return new TrackProgress(player.Schedule, player.Duration, !player.Pause,
                NullIfEmpty(player.Title), NullIfEmpty(player.Artists), NullIfEmpty(player.Album),
                NullIfEmpty(player.Identity), NullIfEmpty(player.Cover));
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"网易云内存读取中断，改用 SMTC 进度：{exception.Message}");
            Detach();
            Backoff();
            return null;
        }
    }

    private void Attach()
    {
        Detach();

        foreach (var candidate in ProcessIdentity.Find("cloudmusic.exe"))
        {
            // PID 会被复用，先核对真实映像再申请只读句柄。
            if (!ProcessIdentity.IsExpectedImage(candidate.ProcessId, "cloudmusic.exe", out _)) continue;

            try
            {
                _reader = new NetEase(candidate.ProcessId);
                _processId = candidate.ProcessId;
                RadioLog.Info($"已接上网易云内存读取（pid={candidate.ProcessId}）");
                return;
            }
            catch (Exception exception)
            {
                RadioLog.Info($"网易云内存读取附加失败（pid={candidate.ProcessId}）：{exception.Message}");
            }
        }
    }

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void Backoff() => _retryAfter = DateTimeOffset.Now + RetryDelay;

    private void Detach()
    {
        _reader?.Dispose();
        _reader = null;
        _processId = 0;
    }

    public void Dispose()
    {
        _disposed = true;
        Detach();
    }
}
