using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Context;

/// <summary>
/// 把一首歌对到作品上。
///
/// 只做四种判断，从可信到不可信排队：
/// 手动关联 → 歌名 + 歌手都以往认过 → 歌曲别名认过 → 歌名相同但歌手不同（分数压到 0.55，默认阈值下不采信）。
/// 不做模糊搜索：ACGN 曲库同名歌多，模糊匹配带来的误判比命中的收益大。
/// 认不出来就老实返回未匹配，界面显示普通音乐状态。
/// </summary>
public sealed class WorkMatcher(LibraryStore store)
{
    public MatchResult Match(TrackIdentity track)
    {
        if (track.NormalizedTitle.Length == 0) return MatchResult.Unmatched;

        if (store.FindKnownRelation(track.NormalizedTitle, track.NormalizedArtist) is { } known)
        {
            return new MatchResult(known.Work, known.Confidence, known.Kind);
        }

        if (store.FindByTrackAlias(track.NormalizedTitle) is { } alias)
        {
            return new MatchResult(alias.Work, alias.Confidence, alias.Kind);
        }

        if (store.FindSameTitleOtherArtist(track.NormalizedTitle) is { } loose)
        {
            return new MatchResult(loose.Work, loose.Confidence, loose.Kind);
        }

        return MatchResult.Unmatched;
    }
}
