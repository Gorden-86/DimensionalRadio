using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Context;

/// <summary>调度需要的输入，一次给齐，免得调度器自己去翻状态。</summary>
public sealed record SceneRequest(
    int TrackId,
    MatchResult Match,
    Scene? CurrentScene,
    bool IsPlaying,
    bool AutoSwitchEnabled,
    double ConfidenceThreshold,
    TimeSpan Cooldown,
    DateTimeOffset LastSwitchAt);

/// <summary>
/// 决定"这首歌该不该动壁纸"：切进场景、关掉场景，还是保持现状。
///
/// 顺序是有讲究的：先看能不能切（暂停、关闭自动都别动），再看有没有可用场景（没有就关掉壁纸），
/// 然后才轮到把握、冷却和"已经是这个场景"的短路。这样 Reason 里说出来的原因就是真正卡住的那一条。
/// </summary>
public sealed class SceneDispatcher(LibraryStore store)
{
    public SceneDecision Decide(SceneRequest request)
    {
        var target = FindTarget(request);

        if (!request.IsPlaying) return SceneDecision.Keep("当前没有播放，保持桌面不变", target);

        // 自动切换关掉以后，切歌不该动壁纸 —— 包括"没场景就把壁纸关掉"这种自动动作。
        if (!request.AutoSwitchEnabled) return SceneDecision.Keep("自动切换已关闭", target);

        // 新歌没有任何可用场景：关掉壁纸，别让上一首的 MV 一直挂在桌面上。
        if (target is null) return SceneDecision.Close("没匹配到场景，关闭壁纸");

        if (!request.Match.Matched) return SceneDecision.Keep("没认出这首歌，保持当前场景", target);

        if (request.Match.Confidence < request.ConfidenceThreshold)
        {
            return SceneDecision.Keep($"识别把握不大（{request.Match.Confidence:P0}），保持当前场景", target);
        }

        if (request.CurrentScene?.Id == target.Id) return SceneDecision.Keep("已经在用这个场景", target);

        if (request.LastSwitchAt != DateTimeOffset.MinValue)
        {
            var elapsed = DateTimeOffset.Now - request.LastSwitchAt;
            if (elapsed < request.Cooldown)
            {
                var remaining = (int)Math.Ceiling((request.Cooldown - elapsed).TotalSeconds);
                return SceneDecision.Keep($"切换冷却中，{remaining} 秒后才会再切", target);
            }
        }

        var reason = request.CurrentScene is null || request.CurrentScene.WorkId != target.WorkId
            ? $"进入作品「{target.WorkName}」的场景"
            : "这首歌指定了专属场景";

        return new SceneDecision(true, false, target, reason);
    }

    /// <summary>歌曲专属场景优先，其次作品默认场景。</summary>
    private Scene? FindTarget(SceneRequest request)
    {
        var own = store.GetSceneForTrack(request.TrackId);
        if (own is not null) return own;

        return request.Match.Work is null ? null : store.GetDefaultScene(request.Match.Work.Id);
    }
}
