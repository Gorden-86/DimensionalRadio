using DimensionalRadio.Plugins;

namespace DimensionalRadio.Plugins.LocalLyrics;

/// <summary>
/// 本地歌词与字幕插件：
/// 1. 实现 ILyricsImporter，支持从「正在播放 → 导入字幕」导入 ASS / SSA / SRT / LRC / KRC / QRC / YRC；
/// 2. 实现 ILyricsPlugin，配置本地歌词目录后，切歌时自动扫描匹配同名本地歌词/字幕文件。
/// </summary>
public sealed class LocalLyricsPlugin : ILyricsImporter, ILyricsPlugin, IOpenSourcePlugin
{
    private static readonly string[] SupportedExtensions = [".ass", ".ssa", ".srt", ".lrc", ".krc", ".qrc", ".yrc"];

    private IPluginContext? _context;

    public string Id => "local-lyrics";
    public string Name => "本地歌词与字幕";
    public string Description => "支持 ASS/SSA/SRT 字幕转歌词，以及 LRC、YRC、KRC、QRC 本地歌词导入与目录自动匹配";
    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    public string Author => "Gorden";
    public string Copyright => "© Gorden";

    public IReadOnlyList<string> Extensions => SupportedExtensions;

    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("Lyricify.Lyrics.Helper", "0.2.1", "MIT",
            "https://github.com/WXRIW/Lyricify-Lyrics-Helper", "KRC / QRC 解密与 YRC / QRC / KRC 解析")
    ];

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("autoMatch", "自动匹配本地目录", "切歌时按歌名扫描下方目录；支持 .ass / .ssa / .srt / .lrc / .yrc / .krc / .qrc",
            PluginSettingType.Flag, "true"),
        new("folders", "本地歌词目录", "自动合并同目录 .tlyric / .romalrc / _qmts / _qmRoma，ASS 按 Style 自动分轨合并译文与罗马音",
            PluginSettingType.Folders, string.Empty)
    ];

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _context.Log("本地歌词与字幕插件已就绪");
    }

    public Task<LyricDocument> ParseAsync(string filePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => LocalLyricsLoader.ParseFile(filePath), cancellationToken);

    public Task<bool> OnTrackChangedAsync(LyricRequest request, ILyricsSink sink,
        CancellationToken cancellationToken = default)
    {
        var autoMatch = (_context?.GetSetting("autoMatch") ?? "true") is not ("0" or "false" or "False");
        var foldersRaw = _context?.GetSetting("folders") ?? string.Empty;
        if (!autoMatch || string.IsNullOrWhiteSpace(foldersRaw) || string.IsNullOrWhiteSpace(request.Title))
            return Task.FromResult(false);

        var folders = foldersRaw
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Directory.Exists)
            .ToArray();
        if (folders.Length == 0) return Task.FromResult(false);

        return Task.Run(() => TryMatchLocal(folders, request, sink, cancellationToken), cancellationToken);
    }

    private bool TryMatchLocal(string[] folders, LyricRequest request, ILyricsSink sink, CancellationToken token)
    {
        var wantedTitle = Normalize(request.CanonicalTitle ?? request.Title);
        var wantedArtist = Normalize(request.CanonicalArtist ?? request.Artist);
        if (wantedTitle.Length == 0) return false;

        string? bestPath = null;
        var bestScore = 0;

        foreach (var folder in folders)
        {
            foreach (var file in EnumerateLyricFiles(folder, token))
            {
                token.ThrowIfCancellationRequested();

                var baseName = Path.GetFileNameWithoutExtension(file);
                if (baseName.EndsWith("_qm", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^3];
                if (baseName.EndsWith("_qmts", StringComparison.OrdinalIgnoreCase) ||
                    baseName.EndsWith("_qmts_tw", StringComparison.OrdinalIgnoreCase) ||
                    baseName.EndsWith("_qmRoma", StringComparison.OrdinalIgnoreCase))
                    continue;

                var normalized = Normalize(baseName);
                if (normalized.Length == 0) continue;

                var score = 0;
                if (normalized == wantedTitle) score = 100;
                else if (wantedTitle.Length >= 2 && normalized.Contains(wantedTitle, StringComparison.Ordinal))
                    score = wantedArtist.Length >= 2 && normalized.Contains(wantedArtist, StringComparison.Ordinal) ? 95 : 80;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestPath = file;
                }
            }
        }

        if (bestPath is null) return false;

        try
        {
            var doc = LocalLyricsLoader.ParseFile(bestPath, "本地歌词");
            sink.Submit(doc);
            _context?.Log($"本地命中：{Path.GetFileName(bestPath)}");
            return true;
        }
        catch (Exception exception)
        {
            _context?.Log($"本地歌词解析失败（{Path.GetFileName(bestPath)}）：{exception.Message}");
            return false;
        }
    }

    private static IEnumerable<string> EnumerateLyricFiles(string root, CancellationToken token)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<string> files;
            IEnumerable<string> subDirs;
            try
            {
                files = Directory.EnumerateFiles(dir);
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                var ext = Path.GetExtension(f);
                if (SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    yield return f;
            }

            foreach (var sub in subDirs) stack.Push(sub);
        }
    }

    private static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var chars = value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }
}
