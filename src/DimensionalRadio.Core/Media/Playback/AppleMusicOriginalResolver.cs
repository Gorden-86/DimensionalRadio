// 用 Apple 公开曲库（itunes.apple.com，免鉴权）把 Apple Music 的译名还原成原名，给歌词第二轮搜索用。
//
// Apple Music 客户端经由系统媒体会话上报的歌名是当前商店区的译名：日文歌播出来是英文名，
// 拿译名去中文歌词源基本搜不到。这里拿译名去曲库 JP/TW 区搜候选、US/CN 区 lookup 对照校验是不是同一首，
// 再按文字脚本挑原名（含假名取日区、含谚文取韩区、只有汉字取陆/台/港），还原不出就返回 null，安静跳过。
//
// 移植自 AF-Media-Bar 的 AppleMusicCatalogPolicy + AppleMusicOriginalMetadataResolver，
// 砍掉两轮评分（这边的广播-提交模型自己会处理先后），相似度判定内联不再引第三方库。
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>Apple 曲库里某地区的一条歌曲记录。</summary>
public sealed record AppleMusicTrack(
    string Region, long TrackId, string Name, string Artist, string Album, double? DurationSeconds, string Genre);

/// <summary>还原出的原名和曲库时长；只拿去搜歌词，不改界面显示。TrackId 是锁定的那条曲库记录，歌词插件拿它直查。</summary>
public sealed record AppleMusicOriginal(
    string Title, string Artist, string Album, string Region, double? DurationSeconds = null, long? TrackId = null);

public sealed class AppleMusicOriginalResolver
{
    private const string SourceMarker = "AppleInc.AppleMusic";
    private const string Endpoint = "https://itunes.apple.com/";
    private const string ArtistAlbumSeparator = " — ";
    private const int CacheCapacity = 128;
    private const int RequestLimit = 18;
    private const int ResultLimit = 25;
    private const int MaximumResponseBytes = 1024 * 1024;
    private const double DurationToleranceSeconds = 2;
    private const double ArtistSimilarityFloor = 0.9;

    // CN、KR 区的 search 不返回结果；JP 区能用译名检索，JP 没有候选时再用 TW 区找华语歌。
    private static readonly string[] SearchRegions = ["JP", "TW"];

    // US 区名称与系统媒体上报的译名一致，CN 区给出华语歌的简体原名；两个区并发 lookup 做校验。
    private static readonly string[] LookupRegions = ["US", "CN"];

    // 都没有偏好地区给出答案时，按这个顺序找任一含中日韩文字且与译名不同的名称。
    private static readonly string[] FallbackRegions = ["JP", "KR", "CN", "TW", "HK", "US"];

    private static readonly TimeSpan NoOriginalLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan BlockedCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RequestWindow = TimeSpan.FromSeconds(60);

    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly object _gate = new();
    private readonly Queue<long> _requestTimes = new();
    private readonly LinkedList<(string Title, string Artist, long Ticks, AppleMusicOriginal? Original)> _cache = new();
    private readonly Dictionary<(string Title, string Artist), LinkedListNode<(string, string, long, AppleMusicOriginal?)>> _cacheIndex = new();
    private long? _blockedAt;

    /// <summary>播放源是不是 Apple Music。参数是系统媒体会话的 SourceAppUserModelId。</summary>
    public static bool IsAppleMusic(string? playbackSourceId) =>
        !string.IsNullOrWhiteSpace(playbackSourceId) &&
        playbackSourceId.Contains(SourceMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析一次原名。命中的结果常驻缓存（带 LRU 淘汰），确认没有原名的缓存 6 小时；
    /// 时长对不上导致的未命中、冷却、限流和网络失败都返回 null 且不写缓存 —— 可能只是切歌瞬间时长还是上一首的。
    /// </summary>
    public async Task<AppleMusicOriginal?> ResolveAsync(
        string title, string artist, string album, double? durationSeconds, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        if (TryGetFromCache(title, artist) is { } cached) return cached;

        try
        {
            // 实机：SMTC 的歌手字段是「歌手 — 专辑」（如「Aya Hirano — 冒険でしょでしょ? - EP」），
            // 拆开才能通过校验；只更新专辑不裁歌手的话，搜索词和歌手校验都带着专辑尾巴，全废。
            var separator = artist.IndexOf(ArtistAlbumSeparator, StringComparison.Ordinal);
            if (separator > 0)
            {
                album = artist[(separator + ArtistAlbumSeparator.Length)..].Trim();
                artist = artist[..separator].Trim();
            }

            var (outcome, original) = await LookUpAsync(title, artist.Trim(), album, durationSeconds, cancellationToken);
            if (outcome is Outcome.Found or Outcome.None)
                SetCache(title, artist, original);
            RadioLog.Info($"[Apple 原名] “{title}” → {outcome}" +
                (original is null ? string.Empty : $" “{original.Title}” / {original.Artist}（{original.Region}）"));
            return original;
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or JsonException
                                              or IOException or FormatException or ObjectDisposedException)
        {
            RadioLog.Warn($"[Apple 原名] “{title}” 解析失败：{exception.GetType().Name}");
            return null;
        }
    }

    /// <summary>一次解析的结论；只有 Found 与 None 写缓存，其余是暂时结论或被拉黑。</summary>
    private enum Outcome
    {
        Found,
        None,
        /// <summary>时长对得上的候选都不通过、按严格规则也没有候选；可能只是系统媒体的时长还停在上一首，不缓存。</summary>
        UnmatchedWithoutDuration,
        /// <summary>被曲库限流或拉黑，在冷却。</summary>
        Blocked
    }

    /// <summary>JP 区搜原名、US/CN 区 lookup 校验，必要时补搜 TW 和补查 KR/HK，最后按文字脚本选原名。</summary>
    private async Task<(Outcome Outcome, AppleMusicOriginal? Original)> LookUpAsync(
        string title, string artist, string album, double? durationSeconds, CancellationToken token)
    {
        // 搜索词先「曲名 歌手」；歌手是一长串角色名和声优时可能零结果，退回只用曲名搜，无关曲目交给校验排除。
        var terms = new[] { $"{title} {artist}".Trim(), title.Trim() }.Where(item => item.Length > 0).Distinct().ToArray();
        var searched = new List<AppleMusicTrack>();
        var searchedRegions = new HashSet<string>(StringComparer.Ordinal);
        var anchors = new List<AppleMusicTrack>();

        for (var index = 0; index < terms.Length && searched.Count == 0; index++)
        {
            // 首个词 JP、TW 分先后试；回退词两区并发，省时间。
            var batches = index == 0
                ? SearchRegions.Select(region => new[] { region }).ToArray()
                : new[] { SearchRegions };
            foreach (var regions in batches)
            {
                var found = await RequestAsync(regions, region => SearchUri(terms[index], region), token);
                if (found is null) return (Outcome.Blocked, null);
                foreach (var region in regions)
                {
                    searched.AddRange(found[region]);
                    searchedRegions.Add(region);
                    if (anchors.Count == 0) anchors.AddRange(FilterByDuration(found[region], durationSeconds));
                }
                if (anchors.Count > 0) break;
            }
        }
        if (searched.Count == 0) return (Outcome.None, null);

        // 时长对得上的候选排前面，lookup 与搜索一样最多带 25 个 id。
        var ids = anchors.Concat(searched).Select(track => track.TrackId).Distinct().Take(ResultLimit).ToArray();
        var lookupResult = await RequestAsync(LookupRegions, region => LookupUri(ids, region), token);
        if (lookupResult is null) return (Outcome.Blocked, null);
        // TW 补搜后要把新区结果并进来，所以 copy 一份可变的。
        var lookups = new Dictionary<string, IReadOnlyList<AppleMusicTrack>>(lookupResult);

        var anchor = SelectCandidate(title, artist, album, durationSeconds, anchors, lookups);
        // JP 区的时长相合候选可能只是无关曲目：校验失败且还没搜过 TW 时补一次，别让它挡住真正的华语原曲。
        if (anchor is null && !searchedRegions.Contains("TW") && terms.Length > 0)
        {
            var taiwan = await RequestAsync(["TW"], region => SearchUri(terms[0], region), token);
            if (taiwan is null) return (Outcome.Blocked, null);
            if (taiwan["TW"].Count > 0)
            {
                searched.AddRange(taiwan["TW"]);
                anchors.AddRange(FilterByDuration(taiwan["TW"], durationSeconds));
                anchors = anchors.DistinctBy(track => track.TrackId).ToList();
                var extraIds = taiwan["TW"].Select(track => track.TrackId).Distinct().Take(ResultLimit).ToArray();
                var extraLookups = await RequestAsync(LookupRegions, region => LookupUri(extraIds, region), token);
                if (extraLookups is null) return (Outcome.Blocked, null);
                foreach (var (region, tracks) in extraLookups)
                    lookups[region] = lookups.TryGetValue(region, out var existing)
                        ? existing.Concat(tracks).DistinctBy(track => track.TrackId).ToList()
                        : tracks;
                anchor = SelectCandidate(title, artist, album, durationSeconds, anchors, lookups);
            }
        }
        // 切歌瞬间系统媒体常沿用上一首的时长，可能筛掉正确曲目、只剩时长碰巧相同的无关曲目。
        // 时长对得上的候选全不通过时，按没有时长处理再校验一遍：曲名与歌手都一致才采用。
        if (anchor is null && durationSeconds is > 0)
            anchor = SelectCandidate(title, artist, album, null, searched, lookups);
        if (anchor is null)
            return (durationSeconds is > 0 ? Outcome.UnmatchedWithoutDuration : Outcome.None, null);

        // 候选在各地区的名称：搜索锚点加上 lookup 里同一首的记录。
        var names = new Dictionary<string, AppleMusicTrack>(StringComparer.Ordinal) { [anchor.Region] = anchor };
        foreach (var (region, tracks) in lookups)
        {
            if (names.ContainsKey(region)) continue;
            if (tracks.FirstOrDefault(track => track.TrackId == anchor.TrackId) is { } match) names[region] = match;
        }

        // 按文字脚本补缺的地区：含假名只认 JP；含谚文或 K-Pop 查 KR；只有汉字时 CN 给不出原名才查 TW、HK，Cantopop 直接查 HK、TW。
        foreach (var region in ExtraRegions(anchor, names))
        {
            var more = await RequestAsync([region], key => LookupUri([anchor.TrackId], key), token);
            if (more is null) return (Outcome.Blocked, null);
            if (more[region].FirstOrDefault(track => track.TrackId == anchor.TrackId) is { } extra) names[region] = extra;
        }

        var original = SelectOriginal(title, artist, anchor, names);
        return (original is null ? Outcome.None : Outcome.Found, original);
    }

    private static Uri SearchUri(string term, string region) =>
        new($"{Endpoint}search?term={Uri.EscapeDataString(term)}&country={region.ToLowerInvariant()}" +
            $"&media=music&entity=song&limit={ResultLimit}");

    private static Uri LookupUri(IReadOnlyCollection<long> trackIds, string region) =>
        new($"{Endpoint}lookup?id={string.Join(",", trackIds)}&country={region.ToLowerInvariant()}" +
            $"&media=music&entity=song&limit={ResultLimit}");

    /// <summary>有时长就只保留相差不超过 2 秒的候选；没有时长时不筛，交给校验要求歌手一致。</summary>
    private static List<AppleMusicTrack> FilterByDuration(IEnumerable<AppleMusicTrack> tracks, double? durationSeconds) =>
        durationSeconds is > 0
            ? tracks.Where(track => track.DurationSeconds is { } seconds &&
                                    Math.Abs(seconds - durationSeconds.Value) <= DurationToleranceSeconds).ToList()
            : tracks.ToList();

    /// <summary>
    /// 任一地区的曲名与系统媒体一致、且同一地区的歌手一致或高度相似才算同一首；没有时长时歌手必须完全一致。
    /// 多个候选都通过时先取专辑一致的（同一首歌常同时收在 EP 和精选集里），再取时长最接近的。
    /// </summary>
    private static AppleMusicTrack? SelectCandidate(string title, string artist, string album, double? durationSeconds,
        IReadOnlyList<AppleMusicTrack> anchors, IReadOnlyDictionary<string, IReadOnlyList<AppleMusicTrack>> lookups)
    {
        var strictArtist = durationSeconds is not > 0;
        var normalizedAlbum = Normalize(album);
        return anchors
            .Select(anchor => (Anchor: anchor, Names: NamesOf(anchor, lookups)))
            .Where(candidate => candidate.Names.Values.Any(track => Matches(title, artist, track, strictArtist)))
            .OrderBy(candidate => normalizedAlbum.Length > 0 && candidate.Names.Values.Any(track => Normalize(track.Album) == normalizedAlbum) ? 0 : 1)
            .ThenBy(candidate => durationSeconds is > 0 && candidate.Anchor.DurationSeconds is { } seconds
                ? Math.Abs(seconds - durationSeconds.Value)
                : 0)
            .Select(candidate => candidate.Anchor)
            .FirstOrDefault();

        static Dictionary<string, AppleMusicTrack> NamesOf(
            AppleMusicTrack anchor, IReadOnlyDictionary<string, IReadOnlyList<AppleMusicTrack>> lookups)
        {
            var names = new Dictionary<string, AppleMusicTrack>(StringComparer.Ordinal) { [anchor.Region] = anchor };
            foreach (var (region, tracks) in lookups)
            {
                if (names.ContainsKey(region)) continue;
                if (tracks.FirstOrDefault(track => track.TrackId == anchor.TrackId) is { } match) names[region] = match;
            }
            return names;
        }
    }

    private static IReadOnlyList<string> ExtraRegions(AppleMusicTrack anchor, IReadOnlyDictionary<string, AppleMusicTrack> names)
    {
        var scripts = ScriptsOf(anchor.Name) | ScriptsOf(anchor.Artist);
        string[] needed;
        if (scripts.HasFlag(Scripts.Kana)) needed = [];
        else if (scripts.HasFlag(Scripts.Hangul) || HasGenre(names, "K-Pop")) needed = ["KR"];
        else if (!scripts.HasFlag(Scripts.Han)) needed = [];
        else if (HasGenre(names, "Cantopop")) needed = ["HK", "TW"];
        else needed = names.TryGetValue("CN", out var china) && ScriptsOf(china.Name) != Scripts.None ? [] : ["TW", "HK"];
        return needed.Where(region => !names.ContainsKey(region)).ToArray();
    }

    /// <summary>
    /// 按文字选原名：含假名取 JP，含谚文取 KR，只有汉字依次取 CN、TW、HK（Cantopop 依次取 HK、TW、CN）。
    /// 偏好地区里第一个含中日韩文字的名称作数；和译名一样说明系统媒体显示的已是原名。
    /// 偏好地区都没有中日韩文字时，回退到任一含中日韩文字且与译名不同的地区；都没有就没有原名。
    /// </summary>
    private static AppleMusicOriginal? SelectOriginal(
        string title, string artist, AppleMusicTrack anchor, IReadOnlyDictionary<string, AppleMusicTrack> names)
    {
        var scripts = ScriptsOf(anchor.Name) | ScriptsOf(anchor.Artist);
        string[] preferred;
        if (scripts.HasFlag(Scripts.Kana)) preferred = ["JP"];
        else if (scripts.HasFlag(Scripts.Hangul) || HasGenre(names, "K-Pop")) preferred = ["KR"];
        else if (!scripts.HasFlag(Scripts.Han)) preferred = [];
        else preferred = HasGenre(names, "Cantopop") ? ["HK", "TW", "CN"] : ["CN", "TW", "HK"];

        foreach (var region in preferred)
        {
            if (!names.TryGetValue(region, out var track) || ScriptsOf(track.Name) == Scripts.None) continue;
            return Differs(title, artist, track) ? Original(track) : null;
        }
        foreach (var region in FallbackRegions)
        {
            if (names.TryGetValue(region, out var track) && ScriptsOf(track.Name) != Scripts.None && Differs(title, artist, track))
                return Original(track);
        }
        return null;
    }

    private static AppleMusicOriginal Original(AppleMusicTrack track) =>
        new(track.Name, track.Artist, track.Album, track.Region, track.DurationSeconds, track.TrackId);

    private static bool Matches(string title, string artist, AppleMusicTrack track, bool strictArtist)
    {
        if (Normalize(title) != Normalize(track.Name)) return false;
        var expected = Normalize(artist);
        var actual = Normalize(track.Artist);
        if (expected == actual) return true;
        return !strictArtist && expected.Length > 0 && actual.Length > 0 &&
               JaroWinkler(expected, actual) >= ArtistSimilarityFloor;
    }

    private static bool Differs(string title, string artist, AppleMusicTrack track) =>
        Normalize(title) != Normalize(track.Name) || Normalize(artist) != Normalize(track.Artist);

    private static bool HasGenre(IReadOnlyDictionary<string, AppleMusicTrack> names, string genre) =>
        names.Values.Any(track => track.Genre.Equals(genre, StringComparison.OrdinalIgnoreCase));

    /// <summary>忽略大小写、全半角与空白差异。</summary>
    private static string Normalize(string? text)
    {
        var builder = new StringBuilder();
        foreach (var character in (text ?? string.Empty).Normalize(NormalizationForm.FormKC))
        {
            if (!char.IsWhiteSpace(character)) builder.Append(char.ToLower(character, CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    [Flags]
    private enum Scripts
    {
        None = 0,
        Kana = 1,
        Hangul = 2,
        Han = 4
    }

    private static Scripts ScriptsOf(string text)
    {
        var scripts = Scripts.None;
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.Value;
            // 中点（U+30FB）在中文名里也常见，不作为假名证据。
            if (value is >= 0x3041 and <= 0x30FF and not 0x30FB || value is >= 0x31F0 and <= 0x31FF or >= 0xFF66 and <= 0xFF9F)
                scripts |= Scripts.Kana;
            else if (value is >= 0xAC00 and <= 0xD7AF or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F)
                scripts |= Scripts.Hangul;
            else if (value is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x3134F)
                scripts |= Scripts.Han;
        }
        return scripts;
    }

    /// <summary>
    /// Jaro-Winkler 相似度（0~1）：系统媒体上报的歌手名和曲库记录常有 feat.、大小写这类小出入，完全相等太苛刻。
    /// </summary>
    private static double JaroWinkler(string first, string second)
    {
        if (first.Length == 0 && second.Length == 0) return 1;
        if (first.Length == 0 || second.Length == 0) return 0;

        // 匹配窗口：超出窗口的两个字符永远配不上对。
        var window = Math.Max(0, Math.Max(first.Length, second.Length) / 2 - 1);
        var firstMatched = new bool[first.Length];
        var secondMatched = new bool[second.Length];
        var matches = 0;

        for (var i = 0; i < first.Length; i++)
        {
            var start = Math.Max(0, i - window);
            var end = Math.Min(i + window + 1, second.Length);
            for (var j = start; j < end; j++)
            {
                if (secondMatched[j] || first[i] != second[j]) continue;
                firstMatched[i] = true;
                secondMatched[j] = true;
                matches++;
                break;
            }
        }
        if (matches == 0) return 0;

        // 按两边配对点的先后顺序对比，错位一次算一次换位。
        var transpositions = 0;
        for (int i = 0, j = 0; i < first.Length; i++)
        {
            if (!firstMatched[i]) continue;
            while (!secondMatched[j]) j++;
            if (first[i] != second[j]) transpositions++;
            j++;
        }
        transpositions /= 2;

        var jaro = (matches / (double)first.Length + matches / (double)second.Length +
                    (matches - transpositions) / (double)matches) / 3;

        // Winkler 前缀加成：开头最多 4 个字符相同就加一点，人名开头就不匹配的很少见。
        var prefix = 0;
        while (prefix < first.Length && prefix < second.Length && prefix < 4 && first[prefix] == second[prefix]) prefix++;
        return jaro + prefix * 0.1 * (1 - jaro);
    }

    /// <summary>按地区并发请求；冷却期内或超出限流时一个都不发，返回 null。</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AppleMusicTrack>>?> RequestAsync(
        IReadOnlyList<string> regions, Func<string, Uri> uriOf, CancellationToken token)
    {
        if (!TryReserve(regions.Count)) return null;
        var responses = await Task.WhenAll(regions.Select(region => GetTracksAsync(uriOf(region), region, token)));
        var byRegion = new Dictionary<string, IReadOnlyList<AppleMusicTrack>>(StringComparer.Ordinal);
        for (var index = 0; index < regions.Count; index++)
        {
            if (responses[index] is not { } tracks) return null;
            byRegion[regions[index]] = tracks;
        }
        return byRegion;
    }

    /// <summary>403/429 视为被曲库拉黑，进入冷却；其它失败状态抛给上层。</summary>
    private async Task<IReadOnlyList<AppleMusicTrack>?> GetTracksAsync(Uri uri, string region, CancellationToken token)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.UserAgent.ParseAdd("DimensionalRadio");
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            lock (_gate) _blockedAt = Environment.TickCount64;
            return null;
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return ParseTracks(await ReadBoundedAsync(stream, token), region);
    }

    /// <summary>冷却和滑动窗口限流在同一把锁里判定，一次占住整批请求的名额；返回 false 表示不能发。</summary>
    private bool TryReserve(int count)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (_blockedAt is { } blockedAt && now - blockedAt < BlockedCooldown.TotalMilliseconds) return false;
            while (_requestTimes.Count > 0 && now - _requestTimes.Peek() >= RequestWindow.TotalMilliseconds)
                _requestTimes.Dequeue();
            if (_requestTimes.Count + count > RequestLimit) return false;
            for (var index = 0; index < count; index++) _requestTimes.Enqueue(now);
            return true;
        }
    }

    private static IReadOnlyList<AppleMusicTrack> ParseTracks(string json, string region)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new FormatException("曲库响应格式不对。");
        var tracks = new List<AppleMusicTrack>();
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Text(item, "kind") != "song" ||
                !item.TryGetProperty("trackId", out var id) || !id.TryGetInt64(out var trackId)) continue;
            var name = Text(item, "trackName");
            if (name.Length == 0) continue;
            double? duration = item.TryGetProperty("trackTimeMillis", out var millis) && millis.TryGetDouble(out var value) && value > 0
                ? value / 1000
                : null;
            tracks.Add(new AppleMusicTrack(region, trackId, name, Text(item, "artistName"), Text(item, "collectionName"),
                duration, Text(item, "primaryGenreName")));
        }
        return tracks;
    }

    private static string Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    /// <summary>响应上限 1 MB，超出直接当格式错误，防曲库抽风塞回大文件。</summary>
    private static async Task<string> ReadBoundedAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(bytes, token)) > 0)
        {
            if (buffer.Length + count > MaximumResponseBytes) throw new FormatException("曲库响应超出大小上限。");
            buffer.Write(bytes, 0, count);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private AppleMusicOriginal? TryGetFromCache(string title, string artist)
    {
        lock (_gate)
        {
            if (!_cacheIndex.TryGetValue((title, artist), out var node)) return null;
            var (cachedTitle, cachedArtist, ticks, original) = node.Value;
            if (original is null && Environment.TickCount64 - ticks >= NoOriginalLifetime.TotalMilliseconds)
            {
                _cache.Remove(node);
                _cacheIndex.Remove((cachedTitle, cachedArtist));
                return null;
            }
            // 命中就挪到队尾：最近用过的留最久。
            _cache.Remove(node);
            _cache.AddLast(node);
            return original;
        }
    }

    private void SetCache(string title, string artist, AppleMusicOriginal? original)
    {
        lock (_gate)
        {
            if (_cacheIndex.TryGetValue((title, artist), out var node))
            {
                _cache.Remove(node);
                _cacheIndex.Remove((title, artist));
            }
            var newNode = _cache.AddLast((title, artist, Environment.TickCount64, original));
            _cacheIndex[(title, artist)] = newNode;
            while (_cache.Count > CacheCapacity)
            {
                var oldest = _cache.First!;
                _cache.RemoveFirst();
                _cacheIndex.Remove((oldest.Value.Item1, oldest.Value.Item2));
            }
        }
    }
}
