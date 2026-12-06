using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>
/// B 站 WBI 签名。
///
/// 2023 年之后 web 接口普遍要求 w_rid 参数，算法是：把参数按名字排序、拼成 query，
/// 末尾接一段由 img_key 和 sub_key 重排出来的密钥，取 MD5。密钥每天从 nav 接口换一次。
///
/// 实现对照 Miaoyww/nons-adapter-bilibili 的 src/wbi.rs（MIT），包括两个反直觉的地方：
/// 子密钥要保留文件扩展名、参数值里要滤掉 !'()* 这四个字符。
/// </summary>
public static class WbiSigner
{
    private static readonly int[] MixinKeyEncTab =
    [
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35, 27, 43, 5, 49, 33, 9, 42, 19, 29,
        28, 14, 39, 12, 38, 41, 13, 37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4, 22, 25,
        54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52
    ];

    /// <summary>从 /x/web-interface/nav 的响应里取两个密钥。</summary>
    public static (string Img, string Sub) ParseKeys(JsonElement nav)
    {
        var imgUrl = nav.GetProperty("wbi_img").GetProperty("img_url").GetString()
                     ?? throw new BilibiliException("nav 里没有 img_url");
        var subUrl = nav.GetProperty("wbi_img").GetProperty("sub_url").GetString()
                     ?? throw new BilibiliException("nav 里没有 sub_url");

        // 图片密钥去掉扩展名，子密钥保留 —— 手机端就是这么算的，照做才对得上。
        var img = Path.GetFileNameWithoutExtension(imgUrl);
        var sub = Path.GetFileName(subUrl);

        if (string.IsNullOrEmpty(img) || string.IsNullOrEmpty(sub))
            throw new BilibiliException("nav 里的 wbi 密钥是空的");

        return (img, sub);
    }

    /// <summary>拼出带 w_rid 的完整 query 字符串。</summary>
    public static string Sign(IReadOnlyDictionary<string, string> parameters, string imgKey, string subKey, long timestampSeconds)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters) sorted[key] = value;
        sorted["wts"] = timestampSeconds.ToString(CultureInfo.InvariantCulture);

        var query = string.Join("&", sorted.Select(pair =>
        {
            // 这四个字符会干扰签名，官方前端也是先滤掉再编码。
            var value = new string(pair.Value.Where(c => c is not ('!' or '\'' or '(' or ')' or '*')).ToArray());
            return $"{Encode(pair.Key)}={Encode(value)}";
        }));

        var hash = MD5.HashData(Encoding.UTF8.GetBytes(query + MixinKey(imgKey, subKey)));
        return $"{query}&w_rid={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>按固定表把两个密钥打乱，取前 32 个字符。</summary>
    public static string MixinKey(string imgKey, string subKey)
    {
        var raw = imgKey + subKey;
        var builder = new StringBuilder(32);

        foreach (var index in MixinKeyEncTab)
        {
            if (index >= raw.Length) continue;

            builder.Append(raw[index]);
            if (builder.Length == 32) break;
        }

        return builder.ToString();
    }

    /// <summary>URL 编码：只留字母数字和 -_.~，其余按 UTF-8 字节转成大写 %XX。</summary>
    private static string Encode(string value)
    {
        var builder = new StringBuilder(value.Length);

        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }
}

/// <summary>B 站接口返回的错误，消息直接给用户看。</summary>
public sealed class BilibiliException(string message) : Exception(message);
