using OpenccNetLib;

namespace DimensionalRadio.Core.Media;

/// <summary>
/// 繁简归一。只用于生成比较键，不影响界面显示的文字。
///
/// 为什么需要：曲库里的「平野綾」和播放器给的「平野绫」指的是同一个人，差一个字形就不该算两首歌。
/// 转换器加载失败时原样返回，匹配退化成按原字面比较，不会把程序搞挂。
/// </summary>
internal static class ChineseText
{
    private static readonly Lazy<Opencc?> Converter = new(Load, LazyThreadSafetyMode.PublicationOnly);

    public static string ToSimplified(string text)
    {
        if (text.Length == 0) return text;

        try
        {
            return Converter.Value?.Convert(text) ?? text;
        }
        catch
        {
            return text;
        }
    }

    /// <summary>提前把词典读进来，别等第一次匹配时才卡一下。</summary>
    public static void WarmUp() => _ = Converter.Value;

    private static Opencc? Load()
    {
        try
        {
            var converter = new Opencc(OpenccConfig.T2S);

            // 词典是懒加载的，先跑一次把转换计划读进来，构造成功才算真的能用。
            _ = converter.Convert("測試");
            return converter;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("繁简转换词典加载失败，匹配按原字面处理", exception);
            return null;
        }
    }
}
