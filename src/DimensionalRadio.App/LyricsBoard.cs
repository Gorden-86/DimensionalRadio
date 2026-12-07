using System.Globalization;
using System.IO;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Media.Playback;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App;

/// <summary>一句的逐字扫描表：相对句首的起止秒和字符数，窗口拿它把"已唱"的部分裁出来。</summary>
internal sealed record ScanWord(double Start, double End, int Chars);

/// <summary>
/// 某一刻桌面歌词该显示什么。Playing=false 时窗口缩成一条，不显示内容。
/// 正文、译文、罗马音各占一行，副行为 null 就不显示那一行。
/// Words 是逐字扫描表，没有逐字数据就是 null（整句常亮）；Elapsed 是句内已唱秒数。
/// </summary>
internal sealed record LyricFrame(bool Playing, string Text, string? Translation, string? Romanization,
    IReadOnlyList<ScanWord>? Words, double Elapsed);

/// <summary>
/// 桌面歌词的数据这半边：跟着系统媒体会话走，换歌时向所有歌词源广播一次，
/// 谁先交词谁先上屏；平时每 16 毫秒算一次当前该显示哪行。窗口只管把字画出来。
///
/// 词只留一首在内存里，切歌直接换，不做磁盘缓存 —— 桌面歌词断网时安静地不显示就行。
/// </summary>
internal sealed class LyricsBoard
{
    // 逐字扫描要跟着帧走，200 毫秒一跳看着像卡带，按 60 帧来。
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(16);

    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private readonly AppleMusicOriginalResolver _appleMusic = new();
    private readonly DispatcherTimer _timer;

    // 各来源交来的词按到达顺序收着，一首歌最多几个源，线性找就够。
    // "自动"用最早交到的那份；用户手动选源只对当前这首歌生效，切歌后自动回到先到先用。
    private readonly List<LyricDocument> _documents = [];
    private string? _activeSource;
    private string _preferredAutoSource = "QQ 音乐";
    private LyricDocument? _current;
    private string _trackKey = string.Empty;
    private double _broadcastDuration;
    private bool _durationRetried;
    private string _status = string.Empty;
    private string? _lastShown;
    private LyricLine? _scanLine;
    private IReadOnlyList<ScanWord>? _scanWords;
    private int _serial;
    private CancellationTokenSource? _broadcastCts;

    // 手上的词都已平移到这个偏移。入库平移到它，偏移插件改数后按差量整体重平移，不会叠加。
    private double _appliedOffset;

    // 最近一次收到提交的那轮广播，用来区分"没人交词"和"已经有人交了"。
    private int _acceptedSerial = -1;

    // 想在桌面上画歌词的面板插件。宿主重载插件时换一批，每帧推之前读这个字段，不现扫 Loaded。
    private IReadOnlyList<ILyricsPanelPlugin> _panels = [];

    // 桌面歌词卡要不要这份数据（窗口可见时开、藏起来时关）。
    // 但只要桌面上还有歌词面板插件、或正在播放页开着，节拍就不能停。
    private bool _windowWants;
    private bool _pageWants;

    // 每帧都过的口子，插件坏了别每帧刷日志：一个插件一轮只记一次。
    private readonly HashSet<string> _panelErrors = new(StringComparer.Ordinal);

    public LyricsBoard(RadioRuntime runtime, PluginHost host)
    {
        _runtime = runtime;
        _host = host;
        _panels = host.LyricsPanels;
        host.Changed += OnPluginsChanged;

        _timer = new DispatcherTimer { Interval = Interval };
        _timer.Tick += (_, _) => Tick();
    }

    private void OnPluginsChanged()
    {
        _panels = _host.LyricsPanels;
        _panelErrors.Clear();
        RefreshTimer();
    }

    /// <summary>每次算出来的东西都推给窗口，窗口自己决定展开还是缩回去。</summary>
    public event Action<LyricFrame>? Updated;

    /// <summary>交来词的来源名，按到达先后排，右键菜单拿它列表。</summary>
    public IReadOnlyList<string> Sources => _documents.Select(item => item.Source).ToArray();

    /// <summary>用户锁定的来源；null = 自动（先到先用）。</summary>
    public string? ActiveSource => _activeSource;

    /// <summary>
    /// 自动模式首选来源：有内存精确读取到的同源 ID（如网易云 songId）时优先同源直拉结果，
    /// 否则退回 QQ 音乐（Apple Music 的曲库 ID 并非内存直读，不走同源置顶）。
    /// </summary>
    private bool IsPreferredSource(string source) =>
        string.Equals(source, _preferredAutoSource, StringComparison.Ordinal);

    /// <summary>切歌词来源：null 回自动（优先当前首选源，没有就先到先用），其余按名字认。</summary>
    public void SetSource(string? source)
    {
        _activeSource = source;
        _current = source is null
            ? _documents.FirstOrDefault(item => IsPreferredSource(item.Source)) ?? _documents.FirstOrDefault()
            : _documents.FirstOrDefault(item => string.Equals(item.Source, source, StringComparison.Ordinal));
        _scanLine = null;
        _lastShown = null;
    }

    public void Start()
    {
        _windowWants = true;
        RefreshTimer();
    }

    public void Stop()
    {
        _windowWants = false;
        RefreshTimer();
    }

    public void SetPageWants(bool wants)
    {
        if (_pageWants == wants) return;
        _pageWants = wants;
        RefreshTimer();
    }

    /// <summary>桌面歌词卡要就开；卡不要但还有歌词面板插件或正在播放页在用，也得开着喂它们。</summary>
    private void RefreshTimer()
    {
        if (_windowWants || _pageWants || _panels.Count > 0)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Tick()
    {
        var playback = _runtime.State.Playback;

        ApplyOffsetIfChanged();

        var trackPresent = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title);
        var playing = trackPresent && playback.IsPlaying;
        var position = PlaybackClock.EstimatePosition(playback, DateTimeOffset.Now);

        if (!playing)
        {
            // 暂停不算在播：桌面卡缩回去，词留着，按播放键回来还能接着用。
            // 桌面歌词面板不缩：暂停时把字冻在原地，跟苹果那边一个待遇。
            PushPanels(false, trackPresent, position);
            Emit(new LyricFrame(false, string.Empty, null, null, null, 0));
            return;
        }

        var key = playback.Title + "\u0001" + playback.Artist;

        if (!string.Equals(key, _trackKey, StringComparison.Ordinal))
        {
            // 元数据一变就扔词重找，这里把变化本身记下来：歌名闪不闪、怎么变的，一抓一个准。
            RadioLog.Info($"[歌词换歌] 键变 旧“{Describe(_trackKey)}” → 新“{Describe(key)}”，位置 {position:0.#}s，时长 {playback.DurationSeconds:0.#}s");
            _trackKey = key;
            _activeSource = null;
            _documents.Clear();
            _current = null;
            _broadcastDuration = playback.DurationSeconds;
            _durationRetried = false;
            Broadcast(playback);
        }
        else if (!_durationRetried && playback.DurationSeconds > 0 && _broadcastDuration > 0 &&
                 Math.Abs(playback.DurationSeconds - _broadcastDuration) >= 15)
        {
            // QQ 音乐切歌瞬间常先推新歌名再更新 Timeline，首帧可能错拿了上一首歌的时长；
            // 一旦真实时长校准回来且差值 ≥15s，用真实时长重搜一次（每首最多一次）。
            RadioLog.Info($"[歌词换歌] 真实时长校准 {_broadcastDuration:0.#}s → {playback.DurationSeconds:0.#}s，用新时长重搜");
            _broadcastDuration = playback.DurationSeconds;
            _durationRetried = true;
            _documents.Clear();
            _current = null;
            Broadcast(playback);
        }

        var (lineIndex, line) = LineAt(position);

        if (line is null)
        {
            // 还没有词可显示，正文放歌名，找词状态放译文那行。
            // 这条路径 16ms 跑一次，显示内容没变就不记日志。
            var shown = $"{playback.Title}\u0001{(_current is null ? "词没在手" : "词在手")}\u0001{_status}";
            if (!string.Equals(shown, _lastShown, StringComparison.Ordinal))
            {
                _lastShown = shown;
                RadioLog.Info($"[歌词换歌] 歌名显示 “{playback.Title}”，{_status}（{(_current is null ? "词没在手" : "词在手，还没进第一行")}），位置 {position:0.#}s");
            }

            PushPanels(true, true, position);
            Emit(new LyricFrame(true, playback.Title, _status, null, null, 0));
            return;
        }

        _lastShown = null;

        var (translation, romanization) = SubtitlesOf(line);

        // 扫描表按行缓存：行没变就复用同一份引用，窗口靠引用相等跳过重复提交。
        if (!ReferenceEquals(line, _scanLine))
        {
            _scanLine = line;
            _scanWords = BuildScanWords(line);
        }

        PushPanels(true, true, position);
        Emit(new LyricFrame(true, WithBackground(line), translation, romanization,
            On("desktop.scan") ? _scanWords : null, Math.Max(0, position - line.Start)));
    }

    /// <summary>
    /// 给桌面上画歌词的插件推一帧。词、行号、位置、句内进度都在这里算好；
    /// 暂停/没歌也推，插件自己看 Playing / HasTrack 决定冻住还是收起来。
    /// </summary>
    private void PushPanels(bool playing, bool hasTrack, double position)
    {
        if (_panels.Count == 0) return;

        var lines = _current?.Lines;
        var index = lines is { Count: > 0 } ? LineIndexAt(lines, position) : -1;
        var elapsed = index >= 0 ? Math.Max(0, position - lines![index].Start) : 0;

        var frame = new LyricsPanelFrame(playing, hasTrack, _current, index, position, elapsed);

        foreach (var panel in _panels)
        {
            try
            {
                panel.OnLyricsFrame(frame);
            }
            catch (Exception exception)
            {
                if (_panelErrors.Add(panel.Id))
                    RadioLog.Warn($"[歌词面板] {panel.Id} 处理帧出错，后续静默", exception);
            }
        }
    }

    /// <summary>副行按设置各看各的开关，一行一个，不往一起拼。</summary>
    private (string? Translation, string? Romanization) SubtitlesOf(LyricLine line)
    {
        var translation = On("desktop.translation") && !string.IsNullOrWhiteSpace(line.Translation)
            ? line.Translation
            : null;
        var romanization = On("desktop.romanization") && !string.IsNullOrWhiteSpace(line.Romanization)
            ? line.Romanization
            : null;

        return (translation, romanization);
    }

    /// <summary>
    /// 偏移插件改了数就把手上的词整体重平移。数据层偏移：入库前就平移好，
    /// 之后任何消费方拿到的都是偏移后的时间轴。插件卸载时 OffsetSeconds 归零，这里自然把手上的词退回原轴。
    /// </summary>
    private void ApplyOffsetIfChanged()
    {
        var offset = _host.LyricsTiming?.OffsetSeconds ?? 0;
        if (offset == _appliedOffset) return;

        var delta = offset - _appliedOffset;
        _appliedOffset = offset;

        for (var index = 0; index < _documents.Count; index++)
            _documents[index] = Shift(_documents[index], delta);

        if (_current is not null)
            _current = _documents.FirstOrDefault(item => string.Equals(item.Source, _current.Source, StringComparison.Ordinal));

        _scanLine = null;
        _lastShown = null;

        // 首行位置一起打出来：偏移到底动没动到显示的那根轴，一眼可查。
        var firstLine = _current?.Lines.Count > 0 ? _current.Lines[0].Start : -1;
        RadioLog.Info($"[歌词偏移] 时间轴整体{(delta >= 0 ? "延后" : "提前")} {Math.Abs(delta):0.##}s → 当前偏移 {_appliedOffset:+0.##;-0.##;0}s，" +
            $"{_documents.Count} 个来源在手{( _current is null ? "" : $"，上屏 {_current.Source} 首行 {firstLine:0.#}s" )}");
    }

    /// <summary>整份歌词按 delta 平移（秒）。逐字的起止跟行一起走，句内相对关系不动；和声自带的那套也一起挪。</summary>
    private static LyricDocument Shift(LyricDocument document, double delta)
    {
        if (delta == 0 || document.Lines.Count == 0) return document;

        var lines = new LyricLine[document.Lines.Count];
        for (var index = 0; index < lines.Length; index++)
        {
            var line = document.Lines[index];

            lines[index] = line with
            {
                Start = line.Start + delta,
                End = line.End + delta,
                Words = ShiftWords(line.Words, delta),
                Background = line.Background is { } background
                    ? background with { Words = ShiftWords(background.Words, delta) }
                    : null
            };
        }

        return document with { Lines = lines };
    }

    private static IReadOnlyList<LyricWord> ShiftWords(IReadOnlyList<LyricWord> words, double delta)
    {
        if (words.Count == 0) return words;

        var shifted = new LyricWord[words.Count];
        for (var index = 0; index < shifted.Length; index++)
            shifted[index] = words[index] with { Start = words[index].Start + delta, End = words[index].End + delta };

        return shifted;
    }

    /// <summary>单行歌词窗没有副行的位置，和声就拼回正文里，括号原样留着。</summary>
    private static string WithBackground(LyricLine line) =>
        line.Background is { } background ? $"{line.Text} {background.Text}" : line.Text;

    /// <summary>把逐字时间折成相对句首的秒数表，没有逐字数据就返回 null（整句常亮）。</summary>
    private static IReadOnlyList<ScanWord>? BuildScanWords(LyricLine line)
    {
        if (line.Words.Count == 0) return null;

        var words = new List<ScanWord>();
        foreach (var word in line.Words)
        {
            if (word.Text.Length == 0) continue;
            words.Add(new ScanWord(word.Start - line.Start, word.End - line.Start, word.Text.Length));
        }

        return words.Count == 0 ? null : words;
    }

    /// <summary>插件设置里的开关，没配过就按默认开着算。</summary>
    private bool On(string key) => _host.GetSetting("lyrics", key) != "0";

    /// <summary>键是"歌名␁艺人"拼的，日志里换成人话。</summary>
    private static string Describe(string key) => key.Replace("\u0001", " | ");

    /// <summary>
    /// 停掉进行中的搜词：序号自增拦住迟到的提交，取消令牌把插件里挂着 HTTP 的任务打断。
    /// 插件的 Shutdown 只能退订以后的事件，管不了正在执行的调用 —— 那些调用不结束，
    /// 插件程序集就被任务栈钉住，GC 收不掉，文件句柄放不开，覆盖安装必占用。
    /// </summary>
    public void StopBroadcast()
    {
        _serial++;
        _broadcastCts?.Cancel();
        _broadcastCts?.Dispose();
        _broadcastCts = null;
        _status = string.Empty;
    }

    /// <summary>
    /// 换歌就去插件要词。请求带序号，切得快时旧结果直接丢掉，上一轮的搜索随切歌取消。
    /// Apple Music 优先去曲库还原原名（约一秒），成功用原名广播一轮，
    /// 失败才用译名直接广播 —— 不跑译名抢答，译名和罗马字歌手在中文歌词源基本是白搜。
    /// </summary>
    private void Broadcast(PlaybackSnapshot playback, bool allowOriginal = true)
    {
        _preferredAutoSource = !string.IsNullOrWhiteSpace(playback.NetEaseSongId)
            ? "网易云"
            : "QQ 音乐";

        var plugins = _host.LyricsPlugins;

        if (plugins.Count == 0)
        {
            _status = "没有装歌词插件";
            return;
        }

        if (allowOriginal && AppleMusicOriginalResolver.IsAppleMusic(playback.SourceId) &&
            On("apple.original") && !string.IsNullOrWhiteSpace(playback.Artist))
        {
            // 占住新序号作废上一轮的迟到提交；解析期间切歌的话，完成回调会按曲目键丢弃结果。
            ++_serial;
            _status = "正在找歌词…";
            _ = ResolveThenBroadcastAsync(playback);
            return;
        }

        var serial = ++_serial;

        // 上一轮还没找完的随切歌取消；插件就算不理会，提交也会被序号拦下。
        _broadcastCts?.Cancel();
        _broadcastCts?.Dispose();
        _broadcastCts = new CancellationTokenSource();

        _status = "正在找歌词…";
        var requested = DateTimeOffset.Now;
        var request = new LyricRequest(playback.Title, playback.Artist, playback.Album,
            playback.DurationSeconds > 0 ? playback.DurationSeconds : null,
            playback.SourceId, playback.CanonicalTitle, playback.CanonicalArtist, playback.CanonicalAlbum,
            playback.AppleSongId)
        {
            NetEaseSongId = playback.NetEaseSongId
        };

        // 广播给每个歌词源，源之间互不认识、互不等待：谁先交词谁先上屏，后交的顶先交的。
        var tasks = plugins.Select(plugin =>
            ProbeAsync(plugin, request, serial, playback.Title, requested, _broadcastCts.Token)).ToArray();
        _ = Task.WhenAll(tasks).ContinueWith(_ => _timer.Dispatcher.BeginInvoke(() => AllSourcesDone(serial, playback.Title)));
    }

    /// <summary>Apple 曲库还原原名和原名歌手；还原出来才播原名轮。解析期间切歌就整体作废。</summary>
    private async Task ResolveThenBroadcastAsync(PlaybackSnapshot playback)
    {
        var original = await _appleMusic.ResolveAsync(playback.Title, playback.Artist, playback.Album,
            playback.DurationSeconds > 0 ? playback.DurationSeconds : null, CancellationToken.None);

        await _timer.Dispatcher.BeginInvoke(() =>
        {
            // 解析期间切歌了：当前键已经不是这首歌，结果整个丢掉。
            var key = playback.Title + "\u0001" + playback.Artist;
            if (!string.Equals(key, _trackKey, StringComparison.Ordinal)) return;

            if (original is not null)
            {
                RadioLog.Info($"[歌词换歌] “{playback.Title}” 还原出原名“{original.Title}” / {original.Artist}，用原名找词（{original.Region} 区）");
                Broadcast(playback with
                {
                    Title = original.Title,
                    Artist = original.Artist,
                    Album = original.Album.Length > 0 ? original.Album : playback.Album,
                    DurationSeconds = original.DurationSeconds ?? playback.DurationSeconds,
                    AppleSongId = original.TrackId?.ToString(CultureInfo.InvariantCulture)
                }, allowOriginal: false);
                return;
            }

            RadioLog.Info($"[歌词换歌] “{playback.Title}” 没还原出原名，按译名直接找");
            Broadcast(playback, allowOriginal: false);
        });
    }

    /// <summary>这一轮的源全找完了。没人交过词才说这首歌没词，交了就不打扰。</summary>
    private void AllSourcesDone(int serial, string title)
    {
        if (serial != _serial || serial == _acceptedSerial) return;

        _status = "这首歌没有歌词";
        RadioLog.Info($"[歌词换歌] “{title}” 所有歌词源都说没有");
    }

    /// <summary>一个歌词源跑一轮。挂了只算它没找到，不能连累别的源。</summary>
    private async Task<bool> ProbeAsync(ILyricsPlugin plugin, LyricRequest request,
        int serial, string title, DateTimeOffset requested, CancellationToken cancellationToken)
    {
        try
        {
            return await plugin.OnTrackChangedAsync(request, new LyricsSink(this, serial, title, requested), cancellationToken);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"[歌词广播] {plugin.Id} 找词出错：{title}", exception);
            return false;
        }
    }

    /// <summary>
    /// 收到一份提交：按来源收进列表，右键菜单才有得选；上屏的只有"当前源"那一份。
    /// 自动 = 先到先用，后交的不顶；锁了源就只认锁的那家。切歌后交到的直接丢弃。
    /// </summary>
    private void Accept(int serial, string title, LyricDocument document, DateTimeOffset requested)
    {
        if (serial != _serial) return;

        // 入库即偏移：交来的词是原始时间轴，先平移到当前偏移，和手上的词保持同一根轴。
        document = Shift(document, _appliedOffset);

        // 同一来源重新交词（重试、重新解析）就顶掉自己那份旧的。
        _documents.RemoveAll(item => string.Equals(item.Source, document.Source, StringComparison.Ordinal));
        _documents.Add(document);

        var shouldAdopt = _activeSource is null
            ? _current is null || (!IsPreferredSource(_current.Source) && IsPreferredSource(document.Source))
            : string.Equals(_activeSource, document.Source, StringComparison.Ordinal);

        if (shouldAdopt)
        {
            _current = document;
            _scanLine = null;
            _lastShown = null;
        }

        _status = string.Empty;
        _acceptedSerial = serial;

        RadioLog.Info($"[歌词换歌] “{title}” ← {document.Source} 交来 {document.Lines.Count} 行，" +
            $"耗时 {(DateTimeOffset.Now - requested).TotalMilliseconds:0} ms（{_documents.Count} 个来源在手）");
    }

    /// <summary>广播时发给每个歌词源的提交通道，投递回 UI 线程落地。</summary>
    private sealed class LyricsSink(LyricsBoard board, int serial, string title, DateTimeOffset requested)
        : ILyricsSink
    {
        public void Submit(LyricDocument document) =>
            board._timer.Dispatcher.BeginInvoke(() => board.Accept(serial, title, document, requested));
    }

    /// <summary>
    /// 手动导入一份字幕文件。按扩展名找认领的插件，解析成词就顶掉现在这份；
    /// 换歌键不动，同一首歌里一直用它，切歌自动回到在线找词。
    /// 导入失败不动现有的词。返回给页面看的消息；卡片状态行同步更新。
    /// </summary>
    public async Task<string> ImportAsync(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var importer = _host.LyricsImporters.FirstOrDefault(plugin =>
            plugin.Extensions.Any(item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase)));

        if (importer is null)
        {
            _status = $"没有插件支持 {extension} 字幕";
            RadioLog.Warn($"[歌词导入] 扩展名 {extension} 没有插件认领：{Path.GetFileName(path)}");
            return _status;
        }

        try
        {
            var requested = DateTimeOffset.Now;
            var document = Shift(await importer.ParseAsync(path), _appliedOffset);

            // 导入的这份直接顶上屏并锁定在当前曲目内（切歌自动恢复自动选源），避免被迟到的在线源顶掉。
            _documents.RemoveAll(item => string.Equals(item.Source, document.Source, StringComparison.Ordinal));
            _documents.Add(document);
            _activeSource = document.Source;
            _current = document;
            _scanLine = null;
            _lastShown = null;
            _status = string.Empty;

            RadioLog.Info($"[歌词导入] {Path.GetFileName(path)} → {document.Lines.Count} 行（{document.Source}），" +
                $"耗时 {(DateTimeOffset.Now - requested).TotalMilliseconds:0} ms");

            return $"已导入 {Path.GetFileName(path)}（{document.Lines.Count} 行）";
        }
        catch (Exception exception)
        {
            _status = "字幕导入失败";
            RadioLog.Warn($"[歌词导入] {Path.GetFileName(path)} 解析失败", exception);

            return $"字幕导入失败：{exception.Message}";
        }
    }

    /// <summary>行是按时间排好的，二分找最后一句已经开始的。只看当前源那份词。</summary>
    private (int Index, LyricLine? Line) LineAt(double position)
    {
        var lines = _current?.Lines;

        if (lines is null || lines.Count == 0) return (-1, null);

        var index = LineIndexAt(lines, position);
        return (index, index < 0 ? null : lines[index]);
    }

    /// <summary>最后一句已经开始的行下标；还没进第一行就是 -1。</summary>
    private static int LineIndexAt(IReadOnlyList<LyricLine> lines, double position)
    {
        var candidate = -1;
        var low = 0;
        var high = lines.Count - 1;

        while (low <= high)
        {
            var middle = (low + high) >> 1;

            if (lines[middle].Start <= position)
            {
                candidate = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return candidate;
    }

    private void Emit(LyricFrame frame) => Updated?.Invoke(frame);
}
