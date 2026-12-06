namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>搜索结果里的一条视频。</summary>
public sealed record BilibiliVideo(
    string Bvid,
    string Title,
    string Author,
    string? Cover,
    string Duration,
    long Play,
    int Pages);

/// <summary>一条可直接下载的流（durl 格式，音视频已封装在一起）。</summary>
public sealed record BilibiliStream(string Url, string Quality, long Size);
