using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Storage;

/// <summary>作品与场景分享包的统一清单（经典曲库包、轻量分享 JSON、离线完整 .drpack 共用）。</summary>
public sealed class WorkPackManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
    public List<WorkPackWork> Works { get; set; } = [];
}

public sealed class WorkPackWork
{
    public string Name { get; set; } = string.Empty;
    public string OriginalName { get; set; } = string.Empty;
    public List<string> Aliases { get; set; } = [];
    public List<WorkPackTrack> Tracks { get; set; } = [];
    public List<WorkPackScene> Scenes { get; set; } = [];
}

public sealed class WorkPackTrack
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public List<string> Aliases { get; set; } = [];
}

public sealed class WorkPackScene
{
    public string Name { get; set; } = string.Empty;
    public string ResourceType { get; set; } = nameof(SceneResourceType.Video);
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true;

    /// <summary>离线完整包内的相对路径（例如 assets/scene-1.mp4）；轻量包为空。</summary>
    public string? AssetFile { get; set; }

    /// <summary>可选参考来源（如 B 站 BV 号，供轻量分享包提示来源）。</summary>
    public string? SourceRef { get; set; }

    /// <summary>调好的壁纸同步偏移（秒），导入并落盘视频后自动恢复。</summary>
    public double? OffsetSeconds { get; set; }

    /// <summary>该场景专属绑定的歌曲标题列表。</summary>
    public List<string> BoundTrackTitles { get; set; } = [];
}

public sealed record WorkPackImportResult(
    int WorksAdded,
    int WorksMerged,
    int TracksAdded,
    int ScenesAdded,
    int AssetsExtracted,
    IReadOnlyList<int>? AddedWorkIds = null);

public sealed record InstalledWorkPackRecord(
    string PackId,
    string Version,
    DateTimeOffset InstalledAt,
    List<int> AddedWorkIds);

public sealed record WorkPackUninstallResult(int RemovedWorks, int KeptWorksWithWallpaper);

/// <summary>
/// 作品库与壁纸场景分享包的导入导出服务。
/// 支持轻量元数据 JSON（.drscene.json / .json）和离线完整包（.drpack / .zip，内含本地视频或图片素材）。
/// </summary>
public static partial class WorkPackService
{
    public const string LightExtension = ".drscene.json";
    public const string FullExtension = ".drpack";
    public const string ShareCodePrefix = "DR1:";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [GeneratedRegex(@"DR1:[A-Za-z0-9_-]{12,}", RegexOptions.CultureInvariant)]
    private static partial Regex ShareCodeRegex();

    /// <summary>生成单场景轻量分享口令（DR1:...），自动附带归属作品、绑定歌曲、BV 号与同步偏移。</summary>
    public static string ExportSceneShareCode(LibraryStore store, int sceneId)
    {
        var manifest = BuildSceneManifest(store, sceneId, includeAssets: false, out _, out var workName, out var sceneName);
        return $"【次元电台】{workName} · {sceneName}{Environment.NewLine}{EncodeShareCode(manifest)}";
    }

    /// <summary>生成整部作品轻量分享口令（DR1:...），含全部歌曲与场景配置。</summary>
    public static string ExportWorkShareCode(LibraryStore store, int workId)
    {
        var manifest = BuildWorkManifest(store, workId, includeAssets: false, out _);
        return $"【次元电台】{manifest.Name}（作品合集）{Environment.NewLine}{EncodeShareCode(manifest)}";
    }

    /// <summary>导出单场景离线完整包（.drpack）：只打当前这一条场景及其本地素材。</summary>
    public static int ExportSceneFullPack(LibraryStore store, int sceneId, string destinationPath)
    {
        var manifest = BuildSceneManifest(store, sceneId, includeAssets: true, out var assetFiles, out _, out _);
        return WriteZipPack(manifest, assetFiles, destinationPath);
    }

    /// <summary>从粘贴文本（支持整条聊天消息）中提取并解析 DR1 口令。</summary>
    public static bool TryParseShareCode(string? text, out WorkPackManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var match = ShareCodeRegex().Match(text);
        if (!match.Success)
        {
            error = "未检测到有效的 DR1 分享口令";
            return false;
        }

        try
        {
            var payload = match.Value[ShareCodePrefix.Length..];
            var compressed = FromBase64Url(payload);
            using var input = new MemoryStream(compressed);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            var json = reader.ReadToEnd();
            manifest = JsonSerializer.Deserialize<WorkPackManifest>(json, CompactJsonOptions);
            if (manifest is null || manifest.Works.Count == 0)
            {
                error = "口令内容为空或格式损坏";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"口令解析失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>直接合并已解析的口令或内存清单。</summary>
    public static WorkPackImportResult ImportManifest(LibraryStore store, WorkPackManifest manifest) =>
        MergeManifest(store, manifest, assetResolver: null);

    private static string EncodeShareCode(WorkPackManifest manifest)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, CompactJsonOptions));
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(jsonBytes, 0, jsonBytes.Length);
        return ShareCodePrefix + ToBase64Url(output.ToArray());
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        var pad = (4 - s.Length % 4) % 4;
        if (pad > 0) s += new string('=', pad);
        return Convert.FromBase64String(s);
    }

    /// <summary>导出单作品轻量 JSON：只含作品、歌曲、场景定义、BV 参考号与壁纸偏移，体积仅几 KB。</summary>
    public static void ExportLightJson(LibraryStore store, int workId, string destinationPath)
    {
        var manifest = BuildWorkManifest(store, workId, includeAssets: false, out _);
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        File.WriteAllText(destinationPath, json);
    }

    /// <summary>导出离线完整包（.drpack）：manifest.json + 本地存在的视频/图片素材打包，导入即落盘可用。</summary>
    public static int ExportFullPack(LibraryStore store, int workId, string destinationPath)
    {
        var manifest = BuildWorkManifest(store, workId, includeAssets: true, out var assetFiles);
        return WriteZipPack(manifest, assetFiles, destinationPath);
    }

    private static int WriteZipPack(
        WorkPackManifest manifest,
        List<(string EntryName, string LocalPath)> assetFiles,
        string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        if (File.Exists(destinationPath)) File.Delete(destinationPath);

        using var archive = ZipFile.Open(destinationPath, ZipArchiveMode.Create);

        var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(manifestEntry.Open()))
            writer.Write(JsonSerializer.Serialize(manifest, JsonOptions));

        // 视频/图片本身已经压缩过，用 NoCompression 打包速度极快且不吃 CPU。
        foreach (var (entryName, localPath) in assetFiles)
            archive.CreateEntryFromFile(localPath, entryName, CompressionLevel.NoCompression);

        return assetFiles.Count;
    }

    private static WorkPackManifest BuildSceneManifest(
        LibraryStore store,
        int sceneId,
        bool includeAssets,
        out List<(string EntryName, string LocalPath)> assetFiles,
        out string workName,
        out string sceneName)
    {
        assetFiles = [];
        var scene = store.GetScene(sceneId) ?? throw new InvalidOperationException("找不到要导出的场景");
        var work = store.GetWork(scene.WorkId) ?? throw new InvalidOperationException("找不到场景所属的作品");
        workName = work.Name;
        sceneName = scene.Name;

        var boundTracks = store.GetSceneTracks(scene.Id);
        var packWork = new WorkPackWork
        {
            Name = work.Name,
            OriginalName = work.OriginalName,
            Aliases = [.. work.Aliases],
            Tracks = boundTracks.Select(track => new WorkPackTrack
            {
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                Aliases = [.. store.GetTrackAliases(track.Id)]
            }).ToList()
        };

        string? assetEntry = null;
        string? sourceRef = null;
        double? offsetSeconds = null;

        if (!string.IsNullOrWhiteSpace(scene.ResourcePath))
        {
            var offsetKey = OffsetKeyFor(scene.ResourcePath);
            if (offsetKey.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
                sourceRef = offsetKey;

            if (store.GetWallpaperOffset(offsetKey) is { } offset)
                offsetSeconds = offset.OffsetSeconds;

            if (includeAssets && File.Exists(scene.ResourcePath))
            {
                var fileName = Path.GetFileName(scene.ResourcePath);
                assetEntry = $"assets/{fileName}";
                assetFiles.Add((assetEntry, scene.ResourcePath));
            }
        }

        packWork.Scenes.Add(new WorkPackScene
        {
            Name = scene.Name,
            ResourceType = scene.ResourceType.ToString(),
            IsDefault = scene.IsDefault,
            IsEnabled = scene.IsEnabled,
            AssetFile = assetEntry,
            SourceRef = sourceRef,
            OffsetSeconds = offsetSeconds,
            BoundTrackTitles = boundTracks.Select(t => t.Title).ToList()
        });

        return new WorkPackManifest
        {
            Name = $"{work.Name} · {scene.Name}",
            Description = includeAssets ? "次元电台离线单场景包" : "次元电台单场景分享口令",
            Works = [packWork]
        };
    }

    /// <summary>导入轻量 JSON 包、经典曲库包或离线完整 .drpack 包（增量合并，不覆盖用户现有手动设定）。</summary>
    public static WorkPackImportResult ImportPack(LibraryStore store, string packagePath, string videoDirectory)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("找不到指定的作品包文件", packagePath);

        var ext = Path.GetExtension(packagePath);
        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            var manifest = JsonSerializer.Deserialize<WorkPackManifest>(File.ReadAllText(packagePath), JsonOptions)
                ?? throw new InvalidDataException("作品包 JSON 格式无效");
            return MergeManifest(store, manifest, assetResolver: null);
        }

        if (string.Equals(ext, FullExtension, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = ZipFile.OpenRead(packagePath);
            var manifestEntry = archive.GetEntry("manifest.json")
                ?? throw new InvalidDataException("压缩包内缺少 manifest.json");

            WorkPackManifest manifest;
            using (var stream = manifestEntry.Open())
                manifest = JsonSerializer.Deserialize<WorkPackManifest>(stream, JsonOptions)
                    ?? throw new InvalidDataException("manifest.json 格式无效");

            Directory.CreateDirectory(videoDirectory);
            var extractedCount = 0;

            string? ResolveAsset(string assetRelativePath)
            {
                var normalized = assetRelativePath.Replace('\\', '/').TrimStart('/');
                var entry = archive.GetEntry(normalized);
                if (entry is null) return null;

                var fileName = Path.GetFileName(normalized);
                if (string.IsNullOrWhiteSpace(fileName)) return null;

                var targetPath = Path.Combine(videoDirectory, fileName);
                if (!File.Exists(targetPath))
                {
                    entry.ExtractToFile(targetPath, overwrite: false);
                    extractedCount++;
                }

                return targetPath;
            }

            var merged = MergeManifest(store, manifest, ResolveAsset);
            return merged with { AssetsExtracted = extractedCount };
        }

        throw new NotSupportedException($"不支持的作品包格式：{ext}");
    }

    private static WorkPackManifest BuildWorkManifest(
        LibraryStore store,
        int workId,
        bool includeAssets,
        out List<(string EntryName, string LocalPath)> assetFiles)
    {
        assetFiles = [];
        var work = store.GetWork(workId) ?? throw new InvalidOperationException("找不到要导出的作品");
        var tracks = store.GetTracksOfWork(workId);
        var scenes = store.GetScenes(workId);

        var packWork = new WorkPackWork
        {
            Name = work.Name,
            OriginalName = work.OriginalName,
            Aliases = [.. work.Aliases],
            Tracks = tracks.Select(track => new WorkPackTrack
            {
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                Aliases = [.. store.GetTrackAliases(track.Id)]
            }).ToList()
        };

        var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scene in scenes)
        {
            string? assetEntry = null;
            string? sourceRef = null;
            double? offsetSeconds = null;

            if (!string.IsNullOrWhiteSpace(scene.ResourcePath))
            {
                var offsetKey = OffsetKeyFor(scene.ResourcePath);
                if (offsetKey.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
                    sourceRef = offsetKey;

                if (store.GetWallpaperOffset(offsetKey) is { } offset)
                    offsetSeconds = offset.OffsetSeconds;

                if (includeAssets && File.Exists(scene.ResourcePath))
                {
                    var fileName = Path.GetFileName(scene.ResourcePath);
                    var entryName = $"assets/{fileName}";
                    var suffix = 1;
                    while (!usedEntryNames.Add(entryName))
                    {
                        var stem = Path.GetFileNameWithoutExtension(fileName);
                        var ext = Path.GetExtension(fileName);
                        entryName = $"assets/{stem}-{suffix++}{ext}";
                    }

                    assetFiles.Add((entryName, scene.ResourcePath));
                    assetEntry = entryName;
                }
            }

            var boundTitles = store.GetSceneTracks(scene.Id).Select(t => t.Title).ToList();

            packWork.Scenes.Add(new WorkPackScene
            {
                Name = scene.Name,
                ResourceType = scene.ResourceType.ToString(),
                IsDefault = scene.IsDefault,
                IsEnabled = scene.IsEnabled,
                AssetFile = assetEntry,
                SourceRef = sourceRef,
                OffsetSeconds = offsetSeconds,
                BoundTrackTitles = boundTitles
            });
        }

        return new WorkPackManifest
        {
            Name = work.Name,
            Description = includeAssets ? "次元电台离线完整作品包" : "次元电台轻量作品分享包",
            Works = [packWork]
        };
    }

    private static WorkPackImportResult MergeManifest(
        LibraryStore store,
        WorkPackManifest manifest,
        Func<string, string?>? assetResolver)
    {
        var worksAdded = 0;
        var worksMerged = 0;
        var tracksAdded = 0;
        var scenesAdded = 0;
        var addedWorkIds = new List<int>();

        var existingWorks = store.GetWorks().ToList();

        foreach (var item in manifest.Works)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;

            var existing = FindMatchingWork(existingWorks, item);
            int workId;

            if (existing is null)
            {
                workId = store.CreateWork(item.Name.Trim(), item.OriginalName.Trim(), item.Aliases);
                var created = store.GetWork(workId);
                if (created is not null) existingWorks.Add(created);
                addedWorkIds.Add(workId);
                worksAdded++;
            }
            else
            {
                workId = existing.Id;
                worksMerged++;

                // 合并新别名，保留用户原有名称和别名不覆盖。
                var mergedAliases = existing.Aliases
                    .Concat(item.Aliases)
                    .Where(a => !string.IsNullOrWhiteSpace(a))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var nextOriginal = string.IsNullOrWhiteSpace(existing.OriginalName)
                    ? item.OriginalName.Trim()
                    : existing.OriginalName;

                if (mergedAliases.Length != existing.Aliases.Count || nextOriginal != existing.OriginalName)
                    store.UpdateWork(workId, existing.Name, nextOriginal, mergedAliases);
            }

            var existingTracks = store.GetTracksOfWork(workId);
            var trackByTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in existingTracks)
                trackByTitle.TryAdd(t.Title, t.Id);

            foreach (var packTrack in item.Tracks)
            {
                if (string.IsNullOrWhiteSpace(packTrack.Title)) continue;

                var track = store.AddTrack(packTrack.Title.Trim(), packTrack.Artist.Trim(), packTrack.Album.Trim());

                var wasLinked = existingTracks.Any(t => t.Id == track.Id);
                if (!wasLinked)
                {
                    store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);
                    tracksAdded++;
                }

                if (packTrack.Aliases.Count > 0)
                {
                    var mergedTrackAliases = store.GetTrackAliases(track.Id)
                        .Concat(packTrack.Aliases)
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    store.SetTrackAliases(track.Id, mergedTrackAliases);
                }

                trackByTitle[packTrack.Title.Trim()] = track.Id;
            }

            var existingScenes = store.GetScenes(workId);
            var hasDefaultScene = existingScenes.Any(s => s.IsDefault);

            foreach (var packScene in item.Scenes)
            {
                if (string.IsNullOrWhiteSpace(packScene.Name)) continue;

                var resourcePath = string.Empty;
                if (!string.IsNullOrWhiteSpace(packScene.AssetFile) && assetResolver is not null)
                    resourcePath = assetResolver(packScene.AssetFile) ?? string.Empty;

                var type = Enum.TryParse<SceneResourceType>(packScene.ResourceType, ignoreCase: true, out var parsed)
                    ? parsed
                    : SceneResourceType.Video;

                var matchedScene = existingScenes.FirstOrDefault(s =>
                    string.Equals(s.Name, packScene.Name.Trim(), StringComparison.OrdinalIgnoreCase));

                int sceneId;
                if (matchedScene is null)
                {
                    var isDefault = packScene.IsDefault && !hasDefaultScene;
                    sceneId = store.CreateScene(workId, packScene.Name.Trim(), resourcePath, type, isDefault);
                    if (isDefault) hasDefaultScene = true;
                    scenesAdded++;
                }
                else
                {
                    sceneId = matchedScene.Id;
                    // 若已有场景没有本地文件、而导入包带来了落盘文件，则补填路径。
                    if (string.IsNullOrWhiteSpace(matchedScene.ResourcePath) && !string.IsNullOrWhiteSpace(resourcePath))
                        store.UpdateScene(matchedScene with { ResourcePath = resourcePath, ResourceType = type });
                }

                if (packScene.BoundTrackTitles.Count > 0)
                {
                    var boundIds = packScene.BoundTrackTitles
                        .Where(title => trackByTitle.ContainsKey(title))
                        .Select(title => trackByTitle[title])
                        .Distinct()
                        .ToArray();
                    if (boundIds.Length > 0) store.SetSceneTracks(sceneId, boundIds);
                }

                if (packScene.OffsetSeconds is { } offsetSec && !string.IsNullOrWhiteSpace(resourcePath))
                {
                    var key = OffsetKeyFor(resourcePath);
                    var bvId = key.StartsWith("BV", StringComparison.OrdinalIgnoreCase) ? key : packScene.SourceRef ?? string.Empty;
                    store.SaveWallpaperOffset(new WallpaperOffset(key, bvId, resourcePath, offsetSec, DateTimeOffset.Now));
                }
                else if (packScene.OffsetSeconds is { } lightOffset && !string.IsNullOrWhiteSpace(packScene.SourceRef))
                {
                    // 轻量包带了 BV 号和偏移：提前写进偏移表，之后用户下载同 BV 号视频直接生效。
                    store.SaveWallpaperOffset(new WallpaperOffset(
                        packScene.SourceRef, packScene.SourceRef, string.Empty, lightOffset, DateTimeOffset.Now));
                }
            }
        }

        return new WorkPackImportResult(worksAdded, worksMerged, tracksAdded, scenesAdded, 0, addedWorkIds);
    }

    private static string InstalledPackRecordPath(string packId) =>
        Path.Combine(AppPaths.Root, "work-packs", $"{packId}.json");

    /// <summary>读取某个作品源包的本地安装记录，未安装返回 null。</summary>
    public static InstalledWorkPackRecord? ReadInstalledPack(string packId)
    {
        var path = InstalledPackRecordPath(packId);
        if (!File.Exists(path)) return null;

        try
        {
            return JsonSerializer.Deserialize<InstalledWorkPackRecord>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>保存或更新作品源包的安装记录（累积记录该包新增的作品 ID，供安全卸载使用）。</summary>
    public static void SaveInstalledPack(string packId, string version, IReadOnlyList<int>? addedWorkIds)
    {
        var existing = ReadInstalledPack(packId);
        var mergedIds = (existing?.AddedWorkIds ?? [])
            .Concat(addedWorkIds ?? [])
            .Distinct()
            .ToList();

        var record = new InstalledWorkPackRecord(packId, version, DateTimeOffset.Now, mergedIds);
        var path = InstalledPackRecordPath(packId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(record, JsonOptions));
    }

    /// <summary>
    /// 安全卸载作品源包：删除该包新增且尚未绑定本地壁纸素材的作品，保留用户已自配壁纸的作品。
    /// </summary>
    public static WorkPackUninstallResult UninstallPack(LibraryStore store, string packId)
    {
        var record = ReadInstalledPack(packId);
        var removed = 0;
        var kept = 0;

        if (record is not null)
        {
            foreach (var workId in record.AddedWorkIds)
            {
                if (store.GetWork(workId) is null) continue;

                var hasUserWallpaper = store.GetScenes(workId)
                    .Any(s => !string.IsNullOrWhiteSpace(s.ResourcePath));
                if (hasUserWallpaper)
                {
                    kept++;
                    continue;
                }

                store.DeleteWork(workId);
                removed++;
            }
        }

        var path = InstalledPackRecordPath(packId);
        if (File.Exists(path)) File.Delete(path);

        return new WorkPackUninstallResult(removed, kept);
    }

    private static Work? FindMatchingWork(IEnumerable<Work> works, WorkPackWork target)
    {
        foreach (var work in works)
        {
            if (string.Equals(work.Name, target.Name, StringComparison.OrdinalIgnoreCase)) return work;
            if (!string.IsNullOrWhiteSpace(target.OriginalName) &&
                string.Equals(work.OriginalName, target.OriginalName, StringComparison.OrdinalIgnoreCase)) return work;
            if (work.Aliases.Any(a => string.Equals(a, target.Name, StringComparison.OrdinalIgnoreCase))) return work;
        }
        return null;
    }

    private static string OffsetKeyFor(string resourcePath)
    {
        var name = Path.GetFileNameWithoutExtension(resourcePath);
        var dash = name.IndexOf('-');
        if (name.StartsWith("BV", StringComparison.OrdinalIgnoreCase) && dash > 2)
            return name[..dash];
        return resourcePath.ToLowerInvariant();
    }
}
