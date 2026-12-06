using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 酷狗的进度补充。
///
/// 酷狗同时开着好几个进程，只有跑播放引擎的那个能读通。读取器自己会挨个试，
/// 这里只负责在失败时退避，别每半秒去枚举一次进程列表。
/// </summary>
public sealed class KuGouPlaybackSupplement : IPlaybackSupplement, IDisposable
{
    private const string SourceMarker = "kugou";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

    private KuGou? _reader;
    private int _emptyReads;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _disposed;

    public bool Matches(string sourceId) => sourceId.Contains(SourceMarker, StringComparison.OrdinalIgnoreCase);

    public TrackProgress? TryRead(PlaybackSnapshot smtc)
    {
        if (_disposed || DateTimeOffset.Now < _retryAfter) return null;

        try
        {
            _reader ??= KuGou.Attach();
            if (_reader is null)
            {
                Backoff();
                return null;
            }

            if (_reader.TryReadPlayback(out var info) && info is not null)
            {
                _emptyReads = 0;

                // 窗口标题解析出来的歌名要和 SMTC 对得上，否则多半是读到了别的窗口。
                if (!SameTitle(info.Title, smtc.Title)) return null;

                return new TrackProgress(info.Position, info.Duration, info.IsPlaying);
            }

            // 连续读空说明附加的那个进程已经不在放了，丢掉重新找。
            if (++_emptyReads >= 3)
            {
                Detach();
                _emptyReads = 0;
                Backoff();
            }

            return null;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"酷狗内存读取中断，改用 SMTC 进度：{exception.Message}");
            Detach();
            Backoff();
            return null;
        }
    }

    private static bool SameTitle(string memoryTitle, string smtcTitle)
    {
        if (string.IsNullOrWhiteSpace(memoryTitle) || string.IsNullOrWhiteSpace(smtcTitle)) return true;

        return string.Equals(SongTitleNormalizer.Key(memoryTitle), SongTitleNormalizer.Key(smtcTitle), StringComparison.Ordinal);
    }

    private void Backoff() => _retryAfter = DateTimeOffset.Now + RetryDelay;

    private void Detach()
    {
        _reader?.Dispose();
        _reader = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Detach();
    }
}
