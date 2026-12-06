using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Plugins;

/// <summary>
/// 仓库清单的本地副本，只留「文件名 → MD5」这张表。
///
/// 启动时要拿它校验本地插件，不能每次都等网络：上次成功拉到的清单存下来，
/// 离线也能加载已经登记过的插件。清单本身改不改由仓库决定，这里只做缓存。
///
/// 落盘内容做了混淆（异或密钥流 + 完整性校验），防的是拿记事本顺手改表绕过校验 ——
/// 这是一道门槛，不是安全边界：能从程序里翻出密钥的人，本来就能改主程序本体。
/// </summary>
public static class PluginIndexCache
{
    /// <summary>混淆格式的标记头，带版本号，以后换算法能识别旧文件。</summary>
    private const string Magic = "DimRadio1.";

    // 异或密钥流分两层，各自 SHA256 派生，加解密各跑一遍（异或自反，顺序无关）。
    // 第一层盐串就是给改表的人看的一句话。拿到任何单独一把都还原不出内容。
    // 故意不绑机器：绑了坑换机用户。
    private const string Key1Text = "Make-changes-on-your-own-and-bear-the-consequences";
    private const string Key2Text = "ZXC741-ASD852-QWE963";
    private static readonly byte[] Key1 = SHA256.HashData(Encoding.UTF8.GetBytes(Key1Text));
    private static readonly byte[] Key2 = SHA256.HashData(Encoding.UTF8.GetBytes(Key2Text));

    private static readonly JsonSerializerOptions JsonOptions = new();
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    public static string FilePath => Path.Combine(AppPaths.Root, "plugin-index.json");

    public static IReadOnlyDictionary<string, string> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Empty();

            var content = File.ReadAllText(FilePath);

            // 旧版本是明文 JSON：读到就顺手转成混淆格式，之后只认新格式。
            if (!content.StartsWith(Magic, StringComparison.Ordinal))
            {
                var legacy = ParseJson(content);
                if (legacy is not null) WriteFiles(legacy);
                return legacy ?? Empty();
            }

            return Decode(content) ?? Empty();
        }
        catch (Exception exception) when (exception is IOException or FormatException or JsonException)
        {
            RadioLog.Warn("插件索引缓存读不出来，按没有缓存处理", exception);
            return Empty();
        }
    }

    private static IReadOnlyDictionary<string, string> Empty() =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string>? ParseJson(string content)
    {
        var cache = JsonSerializer.Deserialize<CacheFile>(content, ReadOptions);
        return cache?.Files is null
            ? null
            : new Dictionary<string, string>(cache.Files, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>清单里登记的文件名和 MD5。首次运行还没有缓存时，拿它当初始信任表。</summary>
    public static Dictionary<string, string> FromEntries(IEnumerable<PluginEntry> plugins)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins)
        {
            if (plugin.HasFile) files[plugin.File!] = plugin.FileMd5!;

            // 依赖和插件本体一视同仁，都要有登记的 MD5。
            if (plugin.Deps is null) continue;

            foreach (var dep in plugin.Deps)
            {
                if (string.IsNullOrWhiteSpace(dep.File) || string.IsNullOrWhiteSpace(dep.Md5)) continue;
                files[dep.File] = dep.Md5;
            }
        }

        return files;
    }

    /// <summary>
    /// 把一批真实哈希并进缓存。安装装完文件之后用它登记，
    /// 记的是盘上算出来的值，不是照抄清单里的 —— 不然本地这份永远被清单的新版本挡在外面。
    /// </summary>
    public static void Merge(IReadOnlyDictionary<string, string> files)
    {
        try
        {
            var current = new Dictionary<string, string>(Load(), StringComparer.OrdinalIgnoreCase);
            foreach (var (name, hash) in files) current[name] = hash;

            Directory.CreateDirectory(AppPaths.Root);
            WriteFiles(current);
        }
        catch (IOException exception)
        {
            RadioLog.Warn("插件索引缓存写不进去", exception);
        }
    }

    // —— 混淆格式：DimRadio1. + Base64(负载)，负载 = JSON 字节 XOR「ZXC123ASD456QWE789」密钥流，尾部附 SHA256 前 8 字节校验 ——

    private static void WriteFiles(Dictionary<string, string> files)
    {
        var json = JsonSerializer.Serialize(new CacheFile { Files = files }, JsonOptions);
        File.WriteAllText(FilePath, Encode(json));
    }

    private static string Encode(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var checksum = SHA256.HashData(payload);

        var bytes = new byte[payload.Length + 8];
        Buffer.BlockCopy(payload, 0, bytes, 0, payload.Length);
        Buffer.BlockCopy(checksum, 0, bytes, payload.Length, 8);
        Xor(bytes);

        return Magic + Convert.ToBase64String(bytes);
    }

    /// <summary>解码混淆内容。校验不过或格式损坏都返回 null，调用方按没有缓存处理。</summary>
    private static IReadOnlyDictionary<string, string>? Decode(string content)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(content[Magic.Length..]);
        }
        catch (FormatException)
        {
            RadioLog.Warn("插件索引缓存不是有效格式，按没有缓存处理");
            return null;
        }

        Xor(bytes);

        if (bytes.Length < 8)
        {
            RadioLog.Warn("插件索引缓存不完整，按没有缓存处理");
            return null;
        }

        var payload = bytes[..^8];
        var checksum = SHA256.HashData(payload);

        for (var i = 0; i < 8; i++)
        {
            if (checksum[i] == bytes[^(8 - i)]) continue;

            RadioLog.Warn("插件索引缓存校验不过（可能被手动改过），按没有缓存处理");
            return null;
        }

        try
        {
            var cache = JsonSerializer.Deserialize<CacheFile>(Encoding.UTF8.GetString(payload), ReadOptions);
            return cache?.Files is null
                ? null
                : new Dictionary<string, string>(cache.Files, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException exception)
        {
            RadioLog.Warn("插件索引缓存内容损坏，按没有缓存处理", exception);
            return null;
        }
    }

    /// <summary>两层密钥流先后异或。异或自反，加解密同一函数。</summary>
    private static void Xor(byte[] bytes)
    {
        Apply(bytes, Key1);
        Apply(bytes, Key2);
    }

    private static void Apply(byte[] bytes, byte[] key)
    {
        for (var i = 0; i < bytes.Length; i++) bytes[i] ^= key[i % key.Length];
    }

    private sealed class CacheFile
    {
        [JsonPropertyName("files")] public Dictionary<string, string>? Files { get; set; }
    }
}
