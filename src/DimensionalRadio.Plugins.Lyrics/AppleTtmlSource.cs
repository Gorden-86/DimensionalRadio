using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DimensionalRadio.Plugins;
using Lyricify.Lyrics.Models;
using Lyricify.Lyrics.Parsers;
using Lyricify.Lyrics.Providers.Web.AppleMusic;
using Lyricify.Lyrics.Searchers;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>
/// Apple 逐字源：Apple 曲库按歌名歌手搜到歌 → 拿 ISRC → lrc.red 社区库取 Apple Music 官方 TTML。
///
/// 官方歌词接口必须登录 token，社区库绕开了这一步：它按 ISRC 收录官方逐字/行级 TTML，
/// 免 token 免搜索。ISRC 是国际录音编码，跟在哪个平台播放无关，Apple 曲库收录的歌都能查。
/// 曲库接口只要网页版公开 token（从官网脚本里抓，自动续期），不碰任何账号。
/// </summary>
internal static partial class AppleTtmlSource
{
    private const string Storefront = "us";

    /// <summary>社区库没公开限流标准，每首歌就一次请求，别加并发补刀。</summary>
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(8);

    private static readonly HttpClient Http = CreateHttp();

    private static string? _accessToken;
    private static DateTimeOffset _tokenExpire;

    /// <summary>TTML 带这三种计时粒度：word 是逐字、line 是行级，none 连时间轴都没有，直接不收。</summary>
    private static bool HasTiming(string ttml) => !ttml.Contains(@"timing=""None""", StringComparison.Ordinal);

    public static async Task<SourceHit> FindAsync(LyricRequest request, CleaningOptions options, CancellationToken token)
    {
        // 宿主从播放中那首歌锁定的曲库 ID，直查最准：跳过按名字搜，也不会撞上翻唱。
        if (request.AppleSongId is { Length: > 0 } songId)
        {
            var direct = await FindByIdAsync(songId, request, options, token);
            if (direct is not null) return direct.Value;
            // 曲库没这首歌（us 区没上架或 ID 失效）才退回按名字搜；lrc.red 没收录就不用搜了，
            // 搜出来还是同一条 ISRC、同一个空结果。
        }

        var (candidates, isrcById) = await SearchCatalogAsync(request, token);
        var (best, score) = LyricsMatcher.PickBest(request, candidates);

        if (best is not AppleMusicSearchResult { Id: var songId2 }
            || !isrcById.TryGetValue(songId2, out var isrc)
            || string.IsNullOrWhiteSpace(isrc))
        {
            return new SourceHit(Source.AppleTtml, null, score);
        }

        return await TakeTtmlAsync(isrc, request, options, score, token);
    }

    /// <summary>按曲库 ID 查 ISRC 再取词；曲库侧查不到返回 null，交给回退搜索。ISRC 到手就是定局，不再兜圈。</summary>
    private static async Task<SourceHit?> FindByIdAsync(string songId, LyricRequest request, CleaningOptions options,
        CancellationToken token)
    {
        var url = $"https://amp-api.music.apple.com/v1/catalog/{Storefront}/songs/{Uri.EscapeDataString(songId)}";

        var accessToken = await EnsureAccessTokenAsync(token);
        if (accessToken is null) return null;

        using var response = await SendCatalogRequestAsync(url, accessToken, token);
        if (!response.IsSuccessStatusCode) return null;

        var payload = await response.Content.ReadFromJsonAsync<SongLookupResponse>(JsonOptions.Web, token);
        var isrc = payload?.Data?.FirstOrDefault()?.Attributes?.Isrc;
        if (string.IsNullOrWhiteSpace(isrc)) return null;

        token.ThrowIfCancellationRequested();

        var ttml = await FetchTtmlAsync(isrc, token);

        token.ThrowIfCancellationRequested();

        if (ttml is null || !HasTiming(ttml)) return new SourceHit(Source.AppleTtml, null, 100);

        var data = TtmlParser.Parse(ttml);
        var (translations, romanizations) = Subtitles(ttml);
        return new SourceHit(Source.AppleTtml,
            LyricParser.Build(data, DisplayName(), request.DurationSeconds, options, translations, romanizations), 100);
    }

    /// <summary>搜索链与 ID 直查共用的取词尾段：TTML 没收录或没时间轴就交个空结果。</summary>
    private static async Task<SourceHit> TakeTtmlAsync(string isrc, LyricRequest request, CleaningOptions options,
        int score, CancellationToken token)
    {
        var ttml = await FetchTtmlAsync(isrc, token);

        token.ThrowIfCancellationRequested();

        if (ttml is null || !HasTiming(ttml)) return new SourceHit(Source.AppleTtml, null, score);

        var data = TtmlParser.Parse(ttml);
        var (translations, romanizations) = Subtitles(ttml);
        return new SourceHit(Source.AppleTtml,
            LyricParser.Build(data, DisplayName(), request.DurationSeconds, options, translations, romanizations), score);
    }

    /// <summary>
    /// 译文和罗马音在 TTML 的 head 里单列一份，按行的 lrc:key 对上号；Lyricify 只啃正文，
    /// 这两坨要自己捞。译文优先中文，没有中文就捡第一份（日文歌常只有英文）；罗马音只认 ja-Latn。
    /// </summary>
    private static (SortedDictionary<int, string>? Translations, SortedDictionary<int, string>? Romanizations)
        Subtitles(string ttml)
    {
        try
        {
            var document = XDocument.Parse(ttml);
            var lrc = XNamespace.Get("http://lrc.red/lyric-ttml-internal");

            var starts = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var line in document.Descendants().Where(element => element.Name.LocalName == "p"))
            {
                var key = line.Attribute(lrc + "key")?.Value;
                var begin = line.Attribute("begin")?.Value;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(begin)) continue;

                if (Seconds(begin) is { } seconds)
                    starts.TryAdd(key, (int)Math.Round(seconds * 1000));
            }

            return (Pick(document, "translations", "translation", starts, "zh-Hans", "zh-Hant", "zh", "zh-CN"),
                Pick(document, "transliterations", "transliteration", starts, "ja-Latn"));
        }
        catch (Exception)
        {
            // 元数据坏了不该拖正文下水：没有副行就按没有处理。
            return (null, null);
        }
    }

    /// <summary>
    /// TTML 的 begin 同一份文件里能混着写：一分钟前是 <c>0.684</c>，之后切成 <c>3:01.201</c>，
    /// 有的还带小时。按冒号拆开逐段进位，三种写法都能落到秒。
    /// </summary>
    private static double? Seconds(string value)
    {
        var parts = value.Split(':');

        if (parts.Length is 0 or > 3) return null;

        var total = 0d;

        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
            total = total * 60 + number;
        }

        return total;
    }

    /// <summary>选一个语言分组，把它名下的「for → 文字」按行首时间铺回时间轴。</summary>
    private static SortedDictionary<int, string>? Pick(XDocument document, string container, string item,
        Dictionary<string, int> starts, params string[] languageOrder)
    {
        var groups = document.Descendants()
            .FirstOrDefault(element => element.Name.LocalName == container)?
            .Descendants().Where(element => element.Name.LocalName == item).ToArray();

        if (groups is not { Length: > 0 }) return null;

        var chosen = groups.FirstOrDefault(group => languageOrder.Contains(Language(group))) ?? groups[0];
        var map = new SortedDictionary<int, string>();

        foreach (var text in chosen.Descendants().Where(element => element.Name.LocalName == "text"))
        {
            var key = text.Attribute("for")?.Value;
            var content = text.Value.Trim();
            if (string.IsNullOrEmpty(key) || content.Length == 0) continue;

            if (starts.TryGetValue(key, out var milliseconds)) map.TryAdd(milliseconds, content);
        }

        return map.Count > 0 ? map : null;
    }

    private static string? Language(XElement group) => group.Attribute(XNamespace.Xml + "lang")?.Value;

    public static string DisplayName() => "Apple 逐字";

    /// <summary>
    /// 搜曲库拿候选：清洗后的搜索词挨个试，命中的歌把 ISRC 记下来。
    /// 官方网页 token 对曲库接口没有配额压力，过期就重抓，不需要冷却逻辑。
    /// </summary>
    private static async Task<(List<ISearchResult> Results, Dictionary<string, string> IsrcById)> SearchCatalogAsync(
        LyricRequest request, CancellationToken token)
    {
        var results = new List<ISearchResult>();
        var isrcById = new Dictionary<string, string>();

        foreach (var query in LyricCleaning.SearchQueries(request))
        {
            if (results.Count > 0) break;

            var songs = await SearchOnceAsync(query, token);
            if (songs is not { Count: > 0 }) continue;

            foreach (var song in songs)
            {
                var attributes = song.Attributes;
                if (string.IsNullOrWhiteSpace(attributes.Name)) continue;

                // 评分走库的候选类型，ISRC 库模型不带，按 songId 记在自己这边。
                results.Add(new AppleMusicSearchResult(new SongData
                {
                    Id = song.Id,
                    Attributes = new SongAttributes
                    {
                        Name = attributes.Name,
                        ArtistName = attributes.ArtistName,
                        AlbumName = attributes.AlbumName,
                        DurationInMillis = attributes.DurationInMillis
                    }
                }));

                if (!string.IsNullOrWhiteSpace(attributes.Isrc)) isrcById[song.Id] = attributes.Isrc;
            }
        }

        return (results, isrcById);
    }

    private static async Task<List<Song>?> SearchOnceAsync(string query, CancellationToken token)
    {
        var url = $"https://amp-api.music.apple.com/v1/catalog/{Storefront}/search" +
                  $"?term={Uri.EscapeDataString(query)}&types=songs&limit=20";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var accessToken = await EnsureAccessTokenAsync(token);
            if (accessToken is null) return null;

            using var response = await SendCatalogRequestAsync(url, accessToken, token);

            // token 被下线就作废重抓一次，正常流程第二轮就命中。
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                _accessToken = null;
                continue;
            }

            if (!response.IsSuccessStatusCode) return null;

            var payload = await response.Content.ReadFromJsonAsync<SearchResponse>(JsonOptions.Web, token);
            return payload?.Results?.Songs?.Data;
        }

        return null;
    }

    /// <summary>按 ISRC 到 lrc.red 取官方 TTML。没收录（404）是常态，不记日志不重试。</summary>
    private static async Task<string?> FetchTtmlAsync(string isrc, CancellationToken token)
    {
        var url = $"https://lrc.red/s/{Uri.EscapeDataString(isrc)}.song.json";

        try
        {
            using var response = await Http.GetAsync(url, token);
            if (!response.IsSuccessStatusCode) return null;

            var song = await response.Content.ReadFromJsonAsync<LrcRedSong>(JsonOptions.Web, token);

            // AI 补的词没有官方对齐，宁可不要。
            if (song?.ByModel == true) return null;

            return string.IsNullOrWhiteSpace(song?.Source) ? null : song.Source;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            LyricsSources.Log?.Invoke($"lrc.red 取词失败（{isrc}）：{exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// 网页版公开 token：官网首页引用的打包脚本里埋着 JWT，抓来按签名 kid 挑发布用的那份。
    /// 有效期以 JWT 自带的 exp 为准，过期了下一首换歌时自动换新。
    /// </summary>
    private static async Task<string?> EnsureAccessTokenAsync(CancellationToken token)
    {
        if (_accessToken is not null && DateTimeOffset.UtcNow < _tokenExpire) return _accessToken;

        var homepage = await Http.GetStringAsync("https://music.apple.com/us/browse", token);
        var scripts = ScriptReference().Matches(homepage).Select(match => match.Value).Distinct().Take(5);

        foreach (var script in scripts)
        {
            string bundle;
            try
            {
                bundle = await Http.GetStringAsync($"https://music.apple.com/assets/{script}", token);
            }
            catch (HttpRequestException)
            {
                continue;
            }

            var best = Tokens().Matches(bundle)
                .Select(match => match.Value)
                .Select(value => (Value: value, Kid: TokenKid(value)))
                .Where(entry => entry.Kid is not null)
                .OrderByDescending(entry => entry.Kid!.Contains("WebPlay", StringComparison.Ordinal))
                .Select(entry => entry.Value)
                .FirstOrDefault();

            if (best is null) continue;

            _accessToken = best;
            _tokenExpire = TokenExpire(best) ?? DateTimeOffset.UtcNow.AddHours(6);
            return _accessToken;
        }

        return null;
    }

    private static async Task<HttpResponseMessage> SendCatalogRequestAsync(string url, string accessToken,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
        return await Http.SendAsync(request, token);
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All
        })
        {
            Timeout = HttpTimeout
        };
        // 裸 UA 会被一些站拒之门外，官方页和社区库都按浏览器请求对待。
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        return client;
    }

    /// <summary>JWT 第二段是 base64url 的 payload，解出 exp 才是真实有效期。</summary>
    private static DateTimeOffset? TokenExpire(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;

        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(DecodeSegment(parts[1])));
            if (document.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds))
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (FormatException)
        {
        }

        return null;
    }

    private static string? TokenKid(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return null;

        try
        {
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(DecodeSegment(parts[0])));
            return document.RootElement.TryGetProperty("kid", out var kid) ? kid.GetString() : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static byte[] DecodeSegment(string segment)
    {
        var base64 = segment.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    [GeneratedRegex(@"index[^""'<>\s]*?\.js")]
    private static partial Regex ScriptReference();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+")]
    private static partial Regex Tokens();

    private sealed class LrcRedSong
    {
        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("byModel")]
        public bool ByModel { get; set; }
    }

    private sealed class SearchResponse
    {
        [JsonPropertyName("results")]
        public ResultsContainer? Results { get; set; }
    }

    /// <summary>曲库单曲直查的响应，顶层就是 data 数组。</summary>
    private sealed class SongLookupResponse
    {
        [JsonPropertyName("data")]
        public List<Song>? Data { get; set; }
    }

    private sealed class ResultsContainer
    {
        [JsonPropertyName("songs")]
        public SongsContainer? Songs { get; set; }
    }

    private sealed class SongsContainer
    {
        [JsonPropertyName("data")]
        public List<Song>? Data { get; set; }
    }

    private sealed class Song
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("attributes")]
        public SongAttributesDto Attributes { get; set; } = new();
    }

    private sealed class SongAttributesDto
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("artistName")]
        public string ArtistName { get; set; } = "";

        [JsonPropertyName("albumName")]
        public string AlbumName { get; set; } = "";

        [JsonPropertyName("durationInMillis")]
        public int DurationInMillis { get; set; }

        [JsonPropertyName("isrc")]
        public string Isrc { get; set; } = "";
    }

    private static class JsonOptions
    {
        public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    }
}
