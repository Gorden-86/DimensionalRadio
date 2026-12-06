namespace DimensionalRadio.App.ViewModels;

/// <summary>开源许可列表里的一条。宿主自己的条目版本和协议写死在代码里，改依赖时要跟着改；插件条目由插件声明。</summary>
public sealed record OpenSourceEntry(string Name, string Version, string License, string Url, string Usage);

/// <summary>
/// 一个插件声明的开源致谢。Header 是分组头那行（作者 · 版本 · 许可 · 基于 SDK），
/// 让人知道每个库是谁带进来的、这个插件自己是什么协议、基于哪版 SDK 构建。
/// </summary>
public sealed record PluginOssGroup(string PluginName, string Header, IReadOnlyList<OpenSourceEntry> Entries);

/// <summary>
/// 用到的开源项目和它们的协议。
///
/// 和 THIRD-PARTY-NOTICES.md 是同一份信息：这里是给界面看的，文件是给发布用的，
/// 加依赖时两边都要改。
/// </summary>
public static class OpenSourceCatalog
{
    public static IReadOnlyList<OpenSourceEntry> All { get; } =
    [
        new("Dubya.WindowsMediaController", "2.5.6", "MIT",
            "https://github.com/DubyaDude/WindowsMediaController", "系统媒体会话（SMTC）接入"),

        new("Microsoft.Data.Sqlite", "11.0.0", "MIT",
            "https://github.com/dotnet/efcore", "本地曲库读写"),

        new("SQLitePCLRaw", "3.0.5", "Apache-2.0",
            "https://github.com/ericsink/SQLitePCL", "SQLite 原生绑定"),

        new("SQLite", "3.53.4", "Public Domain",
            "https://sqlite.org", "数据库引擎"),

        new("OpenccNetLib", "1.7.0", "MIT",
            "https://github.com/laisuk/OpenccNet", "繁简转换，用于匹配键归一"),

        new("System.Formats.Cbor", "11.0.0", "MIT",
            "https://github.com/dotnet/runtime", "CBOR 编解码（抬版本避开安全公告）"),

        new("NAudio", "3.1.0", "MIT",
            "https://naudio.github.io/NAudio/", "系统输出设备的回环音频采集与共享频谱"),

        new("CommunityToolkit.Mvvm", "8.4.0", "MIT",
            "https://github.com/CommunityToolkit/dotnet", "界面状态与命令"),

        new("Markdown.Xaml", "1.0.0", "MIT",
            "https://github.com/theunrepentantgeek/Markdown.XAML", "许可证、隐私政策弹窗里的 Markdown 渲染"),

        new("AF Media Bar", "1.7.1", "MIT",
            "https://github.com/Fervent-Tempo/AF-Media-Bar", "标题清洗规则；网易云 / 酷狗内存读取移植自该项目"),

        new("NetEase-Cloud-Music-DiscordRPC", "—", "MIT",
            "https://github.com/Kxnrl/NetEase-Cloud-Music-DiscordRPC", "上述内存读取的上游实现")
    ];
}
