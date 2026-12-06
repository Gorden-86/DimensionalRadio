using System.Net;
using System.Net.Http;
using System.Text.Json;
using DimensionalRadio.Plugins;
using QRCoder;

namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>
/// B 站扫码登录。
///
/// 流程就两步：申请二维码拿到 qrcode_key，然后按秒轮询看用户扫了没有。
/// 成功那一次响应的 Set-Cookie 里带着 SESSDATA 等凭据，拼成 Cookie 字符串交给宿主保存。
///
/// 这里的 HttpClient 关掉了自动 Cookie 处理 —— 只有手动读 Set-Cookie 才拿得到原始凭据。
/// </summary>
public sealed class BilibiliLogin
{
    private const string GenerateUrl = "https://passport.bilibili.com/x/passport-login/web/qrcode/generate";
    private const string PollUrl = "https://passport.bilibili.com/x/passport-login/web/qrcode/poll";

    private const string MobileUa =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 14_0_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 BiliApp/6.66.0";

    /// <summary>成功后要留下来的几个字段，别的没用。</summary>
    private static readonly string[] WantedCookies =
        ["SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid", "buvid3", "buvid4"];

    private static readonly HttpClient Http = CreateClient();

    public async Task<QrLoginSession> BeginAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, GenerateUrl);
        Prepare(request);

        using var response = await Http.SendAsync(request, cancellationToken);
        using var document = await ReadJsonAsync(response, cancellationToken);

        var data = document.RootElement.GetProperty("data");
        var url = data.GetProperty("url").GetString() ?? throw new PluginException("登录接口没给二维码地址");
        var key = data.GetProperty("qrcode_key").GetString() ?? throw new PluginException("登录接口没给二维码 key");

        return new QrLoginSession(key, url, RenderQr(url));
    }

    public async Task<QrLoginResult> PollAsync(QrLoginSession session, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{PollUrl}?qrcode_key={Uri.EscapeDataString(session.Key)}");
        Prepare(request);

        using var response = await Http.SendAsync(request, cancellationToken);

        // 成功那一次的凭据在 Set-Cookie 里，要在读完正文前先拿出来。
        var cookie = ExtractCookie(response);
        using var document = await ReadJsonAsync(response, cancellationToken);

        var data = document.RootElement.GetProperty("data");
        var code = data.TryGetProperty("code", out var codeElement) ? codeElement.GetInt32() : -1;
        var message = data.TryGetProperty("message", out var messageElement) ? messageElement.GetString() ?? "" : "";

        return code switch
        {
            0 when !string.IsNullOrEmpty(cookie) => new QrLoginResult(QrLoginState.Success, cookie, "登录成功"),
            0 => new QrLoginResult(QrLoginState.Failed, null, "登录成功但没拿到凭据，重试一次"),
            86101 => new QrLoginResult(QrLoginState.Waiting, null, "等手机扫码"),
            86090 => new QrLoginResult(QrLoginState.Scanned, null, "扫到了，等手机上点确认"),
            86038 => new QrLoginResult(QrLoginState.Expired, null, "二维码过期了，重新来一次"),
            _ => new QrLoginResult(QrLoginState.Failed, null, string.IsNullOrEmpty(message) ? $"登录失败（{code}）" : message)
        };
    }

    /// <summary>把二维码地址画成 PNG。插件自己带生成库，宿主不用管二维码这回事。</summary>
    private static byte[] RenderQr(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.Q);

        return new PngByteQRCode(data).GetGraphic(8);
    }

    private static void Prepare(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", MobileUa);
        request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        request.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new PluginException($"登录接口返回 HTTP {(int)response.StatusCode}");

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new PluginException("登录接口返回的不是 JSON");
        }

        var root = document.RootElement;
        var code = root.TryGetProperty("code", out var codeElement) ? codeElement.GetInt32() : 0;

        if (code != 0)
        {
            var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
            document.Dispose();
            throw new PluginException($"登录接口返回错误 {code}：{message}");
        }

        return document;
    }

    private static string? ExtractCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;

        var pairs = new List<string>();

        foreach (var value in values)
        {
            var first = value.Split(';')[0];
            var separator = first.IndexOf('=');
            if (separator <= 0) continue;

            var name = first[..separator].Trim();
            var content = first[(separator + 1)..].Trim();

            if (string.IsNullOrEmpty(content)) continue;
            if (!WantedCookies.Contains(name, StringComparer.Ordinal)) continue;

            pairs.Add($"{name}={content}");
        }

        // 少了这两个等于没登录，宁可当失败。
        return pairs.Any(p => p.StartsWith("SESSDATA=", StringComparison.Ordinal)) &&
               pairs.Any(p => p.StartsWith("bili_jct=", StringComparison.Ordinal))
            ? string.Join("; ", pairs)
            : null;
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { UseCookies = false };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }
}
