using System.Globalization;

namespace DimensionalRadio.Plugins;

/// <summary>
/// 插件契约。主程序只认这个接口，插件实现放在独立 DLL 里，运行时从 plugins 目录加载。
///
/// 接口保持窄：插件能读自己的设置、能让宿主把它做成场景，别的什么都不碰。
/// 版本兼容靠程序集上的 <see cref="PluginContractAttribute"/> —— 契约改了就把
/// src/Directory.Build.props 里的版本号加一，声明对不上的插件在实例化之前就被拒载。
/// </summary>
public interface IRadioPlugin
{
    /// <summary>唯一标识，小写短横线。</summary>
    string Id { get; }

    string Name { get; }

    string Description { get; }

    string Version { get; }

    /// <summary>插件作者名。不重写时宿主自动回退读程序集的 Authors/Company 元数据。</summary>
    string Author => string.Empty;

    /// <summary>插件版权声明（如 "© 2026 Author"）。不重写时宿主自动回退读程序集的 Copyright 属性。</summary>
    string Copyright => string.Empty;

    /// <summary>作者或项目主页 URL（选填）。不重写时宿主回退读程序集 PluginHomepage 元数据。</summary>
    string Homepage => string.Empty;

    /// <summary>这个插件要往设置页加哪些项。空数组表示不需要配置。</summary>
    IReadOnlyList<PluginSetting> Settings { get; }

    /// <summary>宿主在加载完插件后调用一次，插件在这里拿上下文、初始化自己。</summary>
    void Initialize(IPluginContext context);

    /// <summary>
    /// 宿主在卸载、重载插件之前调用：关窗口、停后台任务、解订阅、放手里的宿主引用。
    /// 默认空实现，没有要清理的资源就不用管，已有插件不用重编。
    /// 可能被调多次，实现要幂等；宿主退出时不保证调它，别拿它当存盘时机。
    /// </summary>
    void Shutdown() { }
}

/// <summary>能让宿主直接搜视频、下视频的插件。插件中心只显示这类插件。</summary>
public interface IVideoSourcePlugin : IRadioPlugin
{
    Task<IReadOnlyList<SourceVideo>> SearchAsync(string keyword, CancellationToken cancellationToken = default);

    /// <summary>
    /// 把一条视频下载到目标目录，返回落地文件。
    /// 存成什么格式由插件决定，宿主只负责拿路径去建场景。
    /// </summary>
    Task<DownloadedVideo> DownloadAsync(SourceVideo video, string targetDirectory,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>搜索结果里的一条。</summary>
public sealed record SourceVideo(string Id, string Title, string Author, string? CoverUrl, string Duration);

/// <summary>一条视频里的一集。单集视频也有一条，Id 是这一集的身份，预览和下载都拿它定位。</summary>
public sealed record SourcePart(string Id, int Page, string Title, string Duration);

/// <summary>
/// 选片面板要的能力：列分P、给预览地址、按集下载。
///
/// 做成可选接口而不是塞进 <see cref="IVideoSourcePlugin"/>：只整条下载的插件不用管这些，
/// 面板检测不到就只显示一个"下载"。契约版本因此不用动，老插件照样能装。
/// </summary>
public interface IVideoPanelPlugin : IVideoSourcePlugin
{
    Task<IReadOnlyList<SourcePart>> GetPartsAsync(SourceVideo video, CancellationToken cancellationToken = default);

    /// <summary>能直接丢给播放器的地址，带声音。下载前先看一眼用的，不落盘。</summary>
    Task<string?> GetPreviewUrlAsync(SourceVideo video, SourcePart part, CancellationToken cancellationToken = default);

    Task<DownloadedVideo> DownloadPartAsync(SourceVideo video, SourcePart part, string targetDirectory,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>判断是否认领该本地视频文件（支持按清晰度重下）。</summary>
    bool CanRedownload(string localPath) => false;

    /// <summary>
    /// 按指定清晰度把已有本地视频重新下载并替换原文件（如 "1080P"、"720P"、"480P"、"360P"）。
    /// 不属于本插件下载的文件或不支持时返回 null。
    /// </summary>
    Task<DownloadedVideo?> RedownloadQualityAsync(string localPath, string quality,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        => Task.FromResult<DownloadedVideo?>(null);
}

/// <summary>下载结果。</summary>
public sealed record DownloadedVideo(string Path, string Quality);

/// <summary>需要扫码登录的插件。二维码图片由插件生成，宿主只负责显示和轮询。</summary>
public interface ILoginPlugin : IRadioPlugin
{
    /// <summary>申请一次登录：拿到二维码和轮询用的 key。</summary>
    Task<QrLoginSession> BeginLoginAsync(CancellationToken cancellationToken = default);

    /// <summary>查一次扫码状态。用户在手机上确认之前会一直返回 Waiting/Scanned。</summary>
    Task<QrLoginResult> PollLoginAsync(QrLoginSession session, CancellationToken cancellationToken = default);
}

/// <summary>一次登录会话。QrPng 是二维码图片的 PNG 字节，宿主直接显示。</summary>
public sealed record QrLoginSession(string Key, string Url, byte[] QrPng);

public enum QrLoginState
{
    Waiting,
    Scanned,
    Expired,
    Success,
    Failed
}

/// <summary>轮询结果。成功时带上可以直接存起来的凭据。</summary>
public sealed record QrLoginResult(QrLoginState State, string? Credential, string Message);

/// <summary>设置项的类型。宿主按类型渲染控件。</summary>
/// <summary>设置项的控件类型。颜色项存 hex 字符串，界面渲染成调色板。</summary>
public enum PluginSettingType
{
    Text,
    Flag,
    Choice,
    Color,
    Folders
}

/// <summary>
/// 设置项的类别。Developer 项不进插件设置页，宿主收进开发者选项小窗（关于页彩蛋入口），
/// 跟普通设置分开摆——调试开关这类东西不该和日常设置混在一页。
/// 插件卸载后，它的开发者选项自然也不会出现。
/// </summary>
public enum PluginSettingCategory
{
    Normal,
    Developer
}

/// <summary>
/// 一个设置项。值统一按字符串存，宿主负责和控件互转。
/// Group 填了就把相邻同名的项收进一个可折叠的抽屉里，GroupHint 是抽屉下面的那行说明。
/// Category 填 Developer 的项不归 Group 管，宿主统一收进「开发者选项」抽屉。
/// </summary>
public sealed record PluginSetting(
    string Key,
    string Label,
    string Description,
    PluginSettingType Type,
    string DefaultValue,
    IReadOnlyList<string>? Choices = null,
    string? Group = null,
    string? GroupHint = null,
    string? ShowWhen = null,
    PluginSettingCategory Category = PluginSettingCategory.Normal)
{
    /// <summary>
    /// 条件显示：填「key=值」时，只有同插件那个设置项的当前值相等，这一项才出现在设置页。
    /// 给"选了自定义才亮出调色板"这类配套项用，平时不占地方。
    /// </summary>
    /// <remarks>
    /// 老的少参数签名留着，老插件二进制不用跟着契约重编。
    /// 9 参这条尤其关键：C# 的可选参数在调用方编译时就展开成完整实参，
    /// SDK 1.3.1 及以前编译的插件二进制里写死的是 9 参构造调用，
    /// 缺了它，那些插件在新宿主上一加载就炸 Method not found。
    /// </remarks>
    public PluginSetting(string key, string label, string description, PluginSettingType type,
        string defaultValue, IReadOnlyList<string>? choices)
        : this(key, label, description, type, defaultValue, choices, null, null, null, PluginSettingCategory.Normal)
    {
    }

    public PluginSetting(string key, string label, string description, PluginSettingType type,
        string defaultValue, IReadOnlyList<string>? choices, string? group, string? groupHint, string? showWhen)
        : this(key, label, description, type, defaultValue, choices, group, groupHint, showWhen, PluginSettingCategory.Normal)
    {
    }

    public PluginSetting(string key, string label, string description, PluginSettingType type, string defaultValue)
        : this(key, label, description, type, defaultValue, null, null, null, null, PluginSettingCategory.Normal)
    {
    }
}

/// <summary>宿主给插件的能力。插件只能通过它读写自己的设置、写日志。</summary>
public interface IPluginContext
{
    /// <summary>读本插件某个设置项的当前值；没配过就是默认值。</summary>
    string GetSetting(string key);

    /// <summary>
    /// 写本插件某个设置项。宿主负责进内存、落盘、把设置页控件同步过来，
    /// 写完会喊插件 <see cref="IRadioPlugin"/> 重新按设置走一遍（桌面面板就是重摆）。
    /// 给频谱上点锁定、右键开关背景框这类"在面板上直接改设置"的入口用。
    /// </summary>
    void SetSetting(string key, string value);

    /// <summary>当前播放封面的原始字节（PNG/JPEG），正在播才有；没有就返回 null。</summary>
    byte[]? GetCoverImage();

    /// <summary>
    /// 当前播放封面的主强调色（带 # 的 hex，例如 #8BB4F6），由宿主按直方图统一提取并缓存。
    /// 没有封面或取色失败返回 null；旧宿主默认返回 null。
    /// </summary>
    string? GetCoverAccent() => null;

    /// <summary>主程序当前配色的强调色，带 # 的 hex（例如 #7DD3FC）。插件做"跟随程序配色"用。</summary>
    string GetThemeAccent();

    /// <summary>
    /// 主程序当前生效主题的完整色盘快照（明暗标记 + 底色/面板/文字/强调/边框）。
    /// 供桌面组件做「跟随程序主题」同步换色与明暗适配；旧宿主默认返回 null。
    /// </summary>
    ThemePalette? GetThemePalette() => null;

    /// <summary>当前播放快照（歌名、歌手、专辑、进度与总时长）。没有会话或旧宿主返回 null。</summary>
    PlaybackInfo? GetPlayback() => null;

    /// <summary>向当前系统媒体会话下发播控指令（上一首、播放/暂停、下一首、拖动进度）。</summary>
    void SendMediaCommand(MediaCommand command, double? seekSeconds = null) { }

    /// <summary>
    /// 读取系统默认输出设备的实时音频频谱电平（0–1），按对数频率划分为 destination.Length 个频段。
    /// 宿主按需启动并在空闲时自动停止回环采集，多个插件共用同一份 FFT 结果。
    /// 返回 true 表示本次读到了有效音频信号；静音或旧宿主默认返回 false（同时清空 destination）。
    /// </summary>
    bool ReadAudioSpectrum(Span<float> destination)
    {
        destination.Clear();
        return false;
    }

    void Log(string message);
}

/// <summary>主程序当前生效主题的色盘快照，所有颜色均为带 # 的 hex（如 #191B23）。</summary>
public sealed record ThemePalette(
    bool IsLight,
    string Background,
    string Panel,
    string PanelAlt,
    string Text,
    string Muted,
    string Accent,
    string Border);

/// <summary>当前播放曲目快照，供媒体卡片这类挂件展示曲名、歌手和进度。</summary>
public sealed record PlaybackInfo(
    bool HasSession,
    bool IsPlaying,
    string Title,
    string Artist,
    string Album,
    double PositionSeconds,
    double DurationSeconds);

/// <summary>插件可向系统媒体会话下发的播控指令。</summary>
public enum MediaCommand
{
    PlayPause,
    Previous,
    Next,
    Seek
}

/// <summary>
/// 歌词源插件。主程序只认歌词长什么样（<see cref="LyricDocument"/>），不管词从哪来：
/// 网络搜的、本地文件解析的、缓存里翻出来的都行，主程序一视同仁。
///
/// 流程是广播-提交：每次换歌，宿主给每个歌词源广播一次换歌通知；
/// 插件收到后自己决定找不找、怎么找、找多快，找到了就往 <see cref="ILyricsSink"/>
/// 提交一份，没找到什么都不用交。多个歌词源并存互不干扰，谁先交到谁先上屏。
/// </summary>
public interface ILyricsPlugin : IRadioPlugin
{
    /// <summary>
    /// 换歌广播。宿主不 await、不催，插件在内部跑异步，慢工出细活随它去。
    /// 返回的 Task 结束表示这一轮找完了；true = 已经往 sink 交过词，false = 没找到。
    /// 抛异常只记日志，不影响别的歌词源。
    /// </summary>
    Task<bool> OnTrackChangedAsync(LyricRequest request, ILyricsSink sink,
        CancellationToken cancellationToken = default);
}

/// <summary>歌词提交通道。每次广播发一个新的 sink，往它交的都算这一首。</summary>
public interface ILyricsSink
{
    /// <summary>交一份歌词，同一首歌里后交的顶先交的。切歌之后才交到的会被丢弃。</summary>
    void Submit(LyricDocument document);
}

/// <summary>
/// 歌词时间轴修饰插件。宿主把歌词源交来的词按 <see cref="OffsetSeconds"/> 整体平移后再入库，
/// 所有消费方（桌面歌词、来源切换、之后接歌词的插件）拿到的都是偏移后的时间轴。
/// 偏移在宿主侧应用，插件本体只管给出数值和调数值的入口。可选接口，普通插件不用实现。
/// </summary>
public interface ILyricsTimingPlugin : IRadioPlugin
{
    /// <summary>当前偏移秒数，正数把歌词延后。宿主每个渲染帧都读，实现要保持轻快（读个字段就够）。</summary>
    double OffsetSeconds { get; }
}

/// <summary>
/// 桌面美化面板插件。往桌面上摆一个常驻的装饰窗（频谱、氛围灯这类），
/// 窗口长什么样、摆在哪、数据从哪来全是插件自己的事，宿主只管喊它一声。
/// </summary>
public interface IDesktopPanelPlugin : IRadioPlugin
{
    /// <summary>
    /// 面板状态可能该变了：宿主在启动、插件重载、设置页保存之后都会调一次。
    /// 插件自己读设置决定摆上桌面、收走还是按新参数重摆。宿主保证在 UI 线程调。
    /// </summary>
    void RefreshPanel();
}

/// <summary>窗口落点与大小：屏幕坐标（DIP），左上角为基准。</summary>
public sealed record PanelBounds(double X, double Y, double Width, double Height);

/// <summary>
/// 纳入宿主窗口注册表的面板窗口。实现它，宿主就能列出这个窗口的锁定状态与位置尺寸，
/// "全体锁定/解锁"也沿着这里下发。注册表只读窗口实例的实时状态，窗口本体还是插件自己的。
/// </summary>
public interface IManagedPanelWindow
{
    /// <summary>窗口显示名，注册表里给人看。</summary>
    string Title { get; }

    /// <summary>当前是否锁定。状态变化时按自家链路写 locked 设置键，宿主靠它收到通报。</summary>
    bool Locked { get; }

    /// <summary>当前落点与大小。</summary>
    PanelBounds Bounds { get; }

    /// <summary>宿主下发：锁定或解锁。实现要立即生效并按自家链路保存（写 locked 设置键）。</summary>
    void SetLocked(bool locked);
}

/// <summary>
/// 位置锁定纳入宿主统一管理的桌面面板。实现它之后：
/// 面板窗口进宿主的窗口注册表（锁定状态、位置尺寸随时可查）；
/// 面板上点锁（写 locked 设置键）宿主自动收到通报；
/// 主程序的"全体锁定/解锁"逐窗下发到 <see cref="IManagedPanelWindow.SetLocked"/>。
/// 可选接口：没实现的面板照常自管，宿主跳过它们。
/// </summary>
public interface ILockablePanelPlugin : IDesktopPanelPlugin
{
    /// <summary>当前摆上桌面的可管理窗口；面板收起时返回空数组，不能返回 null。</summary>
    IReadOnlyList<IManagedPanelWindow> ManagedWindows { get; }
}

/// <summary>
/// 歌词显示面板插件。宿主把"现在该显示哪一行、这一行唱到哪了"按帧推过来，
/// 插件自己决定画成什么样：单行卡、苹果风多行、卡拉 OK 都行。
/// 面板的开关、摆放、锁定照 <see cref="IDesktopPanelPlugin"/> 和 <see cref="ILockablePanelPlugin"/> 的规矩来。
/// 可选接口，普通面板不实现就不推帧。
/// </summary>
public interface ILyricsPanelPlugin : IDesktopPanelPlugin
{
    /// <summary>
    /// 每帧的歌词状态，UI 线程调，节奏和桌面歌词一样（约 60 帧）。
    /// 暂停、没词、没歌也会推，插件看字段自己决定显隐和冻结。
    /// 这个口子每帧都过，实现要轻：重排、重量只在行变化时做。
    /// </summary>
    void OnLyricsFrame(LyricsPanelFrame frame);
}

/// <summary>
/// 一帧歌词状态。Document 只在换词、换源、改偏移时换成新对象，按引用比就知道要不要重排。
/// Position 是绝对播放秒数（已含偏移插件给过的偏移）；Elapsed 是当前行已经唱了几秒；
/// LineIndex 是当前行进到哪了，-1 表示还没进第一行（前奏或没词）。
/// </summary>
public sealed record LyricsPanelFrame(
    bool Playing,
    bool HasTrack,
    LyricDocument? Document,
    int LineIndex,
    double Position,
    double Elapsed);

/// <summary>
/// 能把本地字幕文件变成歌词的插件。ASS、SRT、LRC，格式五花八门，
/// 主程序不关心文件长什么样、词从哪来，只认解析出来的 <see cref="LyricDocument"/>。
/// 谁会解析谁声明扩展名，宿主按扩展名把文件路由过来，一个文件只问一个插件。
///
/// 和 <see cref="ILyricsPlugin"/> 互相独立：歌词插件可以只搜词、只做导入、或两个都做。
/// </summary>
public interface ILyricsImporter : IRadioPlugin
{
    /// <summary>能吃的文件扩展名，小写带点，如 ".ass"、".srt"。</summary>
    IReadOnlyList<string> Extensions { get; }

    /// <summary>
    /// 把文件解析成带时间轴的歌词。文件坏了、格式不对就抛 <see cref="PluginException"/>，
    /// 消息直接显示给用户；ASS 的逐字标签有逐字时长，映射成 <see cref="LyricWord"/>
    /// 就能吃到逐字扫描，没有就整句常亮。
    /// </summary>
    Task<LyricDocument> ParseAsync(string filePath, CancellationToken cancellationToken = default);
}

/// <summary>
/// 一次找词的请求。时长用来分辨同名不同版本，不知道就传 null。
///
/// PlaybackSourceId 是 SMTC 的播放器身份（AUMID），插件按它给不同播放器套不同的清洗规则；
/// Canonical 三件套是宿主从播放器内存里读到的干净元数据（站内标准名），拿不到就是 null，
/// 拿到时拿它搜词比 SMTC 原文准得多。AppleSongId 是宿主查 Apple 曲库时精确锁定的那首歌
/// （Apple Music 播放时才有），拿它直查可以跳过按名字搜——旧插件可以完全不碰这些字段。
/// </summary>
public sealed record LyricRequest(string Title, string Artist, string Album, double? DurationSeconds,
    string? PlaybackSourceId = null, string? CanonicalTitle = null, string? CanonicalArtist = null,
    string? CanonicalAlbum = null, string? AppleSongId = null)
{
    /// <summary>
    /// 网易云客户端内存里精确读到的歌曲 ID（网易云播放时才有）。
    /// 网易云歌词源拿它直拉歌词 API，跳过按名字搜索；独立 init 属性保持旧插件二进制兼容。
    /// </summary>
    public string? NetEaseSongId { get; init; }
}

/// <summary>逐字的一片：起止秒数和这几个字。</summary>
public readonly record struct LyricWord(double Start, double End, string Text);

/// <summary>
/// 背景和声：跟主行叠在一起唱的第二声部，面板上摆成主行下面一行小字。
/// Words 是它自己的逐字时间；为空说明这个声部只对到行级。
/// </summary>
public sealed record LyricBackground(string Text, IReadOnlyList<LyricWord> Words);

/// <summary>
/// 一行歌词。Start / End 是秒；译文、音译没有就是 null；
/// Words 为空说明这行只对到行级；Background 是同一句里的和声，没有就是 null。
/// </summary>
public sealed record LyricLine(
    double Start,
    double End,
    string Text,
    string? Translation,
    string? Romanization,
    IReadOnlyList<LyricWord> Words,
    LyricBackground? Background = null);

/// <summary>一首歌的歌词。行已按时间排好，Source 是给人看的来源名。</summary>
public sealed record LyricDocument(IReadOnlyList<LyricLine> Lines, string Source);

/// <summary>插件自己的错误，消息直接显示给用户。</summary>
public sealed class PluginException(string message) : Exception(message);

/// <summary>
/// 引入了第三方开源库的插件在这里声明它们。宿主把这些汇总进设置页的开源许可列表，
/// 让"谁的代码在跑、用的谁的协议"能一眼对上。没引入外部库就不用实现，
/// 可选接口不牵动契约版本 —— 像 <see cref="IVideoPanelPlugin"/> 一样按需实现。
/// </summary>
public interface IOpenSourcePlugin : IRadioPlugin
{
    /// <summary>插件引入的第三方开源库，一条一个。SDK 包和系统运行时不用声明。</summary>
    IReadOnlyList<OssNotice> OpenSourceNotices { get; }
}

/// <summary>一条开源致谢，五个字段和宿主开源列表一一对应。</summary>
public sealed record OssNotice(string Name, string Version, string License, string Url, string Usage);

/// <summary>
/// 需要声明隐私政策或使用协议的插件实现此接口（可选，不实现则无需声明）。
/// 宿主只把已加载插件的隐私政策动态附在主程序隐私政策下方，未安装的插件不会出现；
/// 安装前弹窗展示的条款则在插件仓库清单（plugins.json）的对应字段中声明。
/// 两个属性均支持 Markdown，返回 null 或空白表示不声明该项。
/// </summary>
public interface ILegalNoticePlugin : IRadioPlugin
{
    /// <summary>插件的隐私政策（Markdown，选填）。</summary>
    string? PrivacyPolicy => null;

    /// <summary>插件的使用协议或免责声明（Markdown，选填）。</summary>
    string? TermsOfUse => null;
}

/// <summary>
/// 契约版本声明，打在程序集上（src/Directory.Build.props 自动注入，值是字符串数字）。
/// 宿主 Abstractions.dll 上的版本就是当前契约；插件 DLL 实例化之前先跟它比对，
/// 对不上直接拒载 —— 免得老 DLL 在构造时用旧签名炸出一堆 Method not found。
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class PluginContractAttribute(string version) : Attribute
{
    public int Version { get; } = int.Parse(version, CultureInfo.InvariantCulture);
}
