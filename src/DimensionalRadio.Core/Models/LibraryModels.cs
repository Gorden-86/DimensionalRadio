namespace DimensionalRadio.Core.Models;

/// <summary>ACGN 作品。别名表用来兜住简繁、日文原名、民间译名这些差异。</summary>
public sealed record Work(int Id, string Name, string OriginalName, IReadOnlyList<string> Aliases);

/// <summary>库里的一首歌。标题和歌手保留播放器给的原文，规范化结果只用于查找。</summary>
public sealed record LibraryTrack(
    int Id,
    string Title,
    string Artist,
    string Album,
    string SourceName);

/// <summary>场景资源类型。Web 是本地网页，Image 是静态图，Video 交给 libmpv 播放。</summary>
public enum SceneResourceType
{
    Video,
    Web,
    Image
}

/// <summary>
/// 一个桌面场景。IsDefault 表示它是不是所属作品的默认场景；
/// 歌曲专属场景靠 SceneTrackRelation 指过来，不占用默认位。
/// </summary>
public sealed record Scene(
    int Id,
    int WorkId,
    string WorkName,
    string Name,
    string ResourcePath,
    SceneResourceType ResourceType,
    bool IsEnabled,
    bool IsDefault);

/// <summary>匹配是怎么得出的，界面上直接说清楚来源。</summary>
public enum MatchKind
{
    None,
    Exact,
    Alias,
    Manual
}

/// <summary>
/// 一次作品匹配的结果。Confidence 是原始分数，要不要采信由调用方按阈值判断；
/// 未匹配时 Work 为 null，界面照常显示普通音乐状态。
/// </summary>
public sealed record MatchResult(Work? Work, double Confidence, MatchKind Kind)
{
    public static MatchResult Unmatched { get; } = new(null, 0, MatchKind.None);

    public bool Matched => Work is not null;
}

/// <summary>
/// 场景调度结论。Target 是"这首歌该用哪个场景"，即使这次不切也填上，界面可以提示"推荐场景"；
/// Reason 是给用户看的一句话，不是日志编码。
/// </summary>
public sealed record SceneDecision(bool ShouldSwitch, bool ShouldClose, Scene? Target, string Reason)
{
    public static SceneDecision Keep(string reason, Scene? target = null) => new(false, false, target, reason);

    /// <summary>切歌后新歌匹配不到任何场景：关掉当前壁纸，桌面恢复系统壁纸。</summary>
    public static SceneDecision Close(string reason) => new(false, true, null, reason);
}

/// <summary>播放历史里的一条，带当时识别到的作品和场景。</summary>
public sealed record PlayHistoryEntry(
    int TrackId,
    string Title,
    string Artist,
    string WorkName,
    string SceneName,
    DateTimeOffset PlayedAt);

/// <summary>
/// 界面需要的完整状态，一次发布，避免各页面各自拼。
/// CurrentScene 是桌面上实际生效的场景，SuggestedScene 是这首歌匹配到的场景；两者可能因为冷却或暂停而不一样。
/// </summary>
public sealed record RadioState(
    PlaybackSnapshot Playback,
    TrackIdentity? Track,
    int? TrackId,
    MatchResult Match,
    Scene? CurrentScene,
    Scene? SuggestedScene,
    string DecisionReason,
    string? WallpaperError,
    DateTimeOffset UpdatedAt)
{
    public static RadioState Empty { get; } = new(
        PlaybackSnapshot.None,
        null,
        null,
        MatchResult.Unmatched,
        null,
        null,
        "等待媒体会话",
        null,
        DateTimeOffset.MinValue);
}
