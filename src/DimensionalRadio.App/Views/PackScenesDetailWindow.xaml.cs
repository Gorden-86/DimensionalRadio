using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>作品包全部场景详情列表窗：展示所有场景缩略图，离线视频支持逐条点击预览。</summary>
public partial class PackScenesDetailWindow : Window
{
    public sealed partial class SceneRowVm(
        string workName,
        string sceneName,
        string? assetEntry,
        string? sourceRef,
        double? offsetSeconds) : ObservableObject
    {
        public string WorkName { get; } = workName;
        public string SceneName { get; } = sceneName;
        public string? AssetEntry { get; } = assetEntry;
        public string? SourceRef { get; } = sourceRef;

        public string Subtitle
        {
            get
            {
                var parts = new List<string> { WorkName };
                if (!string.IsNullOrWhiteSpace(AssetEntry)) parts.Add("离线素材");
                else if (!string.IsNullOrWhiteSpace(SourceRef)) parts.Add(SourceRef);
                if (offsetSeconds is { } off) parts.Add($"偏移 {off:+0.0;-0.0;0.0}s");
                return string.Join(" · ", parts);
            }
        }

        [ObservableProperty] private ImageSource? _thumbnail;
        [ObservableProperty] private string? _extractedPath;
        [ObservableProperty] private bool _canPreviewVideo;
    }

    private readonly string? _packFilePath;
    private readonly string _tempDir;
    private readonly ObservableCollection<SceneRowVm> _rows = [];
    private readonly CancellationTokenSource _cts = new();

    public PackScenesDetailWindow(WorkPackManifest manifest, string? packFilePath, string tempDir)
    {
        InitializeComponent();
        _packFilePath = packFilePath;
        _tempDir = tempDir;

        var title = string.IsNullOrWhiteSpace(manifest.Name)
            ? (manifest.Works.FirstOrDefault()?.Name ?? "作品包")
            : manifest.Name;
        HeaderTitle.Text = title;

        foreach (var work in manifest.Works)
        {
            foreach (var scene in work.Scenes)
            {
                _rows.Add(new SceneRowVm(work.Name, scene.Name, scene.AssetFile, scene.SourceRef, scene.OffsetSeconds));
            }
        }

        HeaderSubtitle.Text = $"共 {_rows.Count} 个场景";
        ScenesList.ItemsSource = _rows;

        Closed += (_, _) =>
        {
            _cts.Cancel();
            _cts.Dispose();
        };
        Loaded += (_, _) => _ = LoadOfflineThumbnailsAsync();
    }

    private async Task LoadOfflineThumbnailsAsync()
    {
        if (string.IsNullOrWhiteSpace(_packFilePath) || !File.Exists(_packFilePath)) return;
        var token = _cts.Token;

        foreach (var row in _rows)
        {
            if (token.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(row.AssetEntry)) continue;

            try
            {
                var extracted = await Task.Run(
                    () => WorkPackService.ExtractAssetToTemp(_packFilePath, row.AssetEntry, _tempDir), token);
                if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(extracted) || !File.Exists(extracted))
                    continue;

                var thumb = await Task.Run(() => BuildThumbnail(extracted), token);
                if (token.IsCancellationRequested) return;

                row.ExtractedPath = extracted;
                row.CanPreviewVideo = IsVideoFile(extracted);
                if (thumb is not null) row.Thumbnail = thumb;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }
        }
    }

    private static ImageSource? BuildThumbnail(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif")
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                using var ms = new MemoryStream(bytes);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 256;
                image.StreamSource = ms;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        }

        return ShellVideoInfo.TryGetThumbnail(path, 320, 180);
    }

    private static bool IsVideoFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" or ".wmv";
    }

    private void PreviewRowClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SceneRowVm row }) return;
        if (string.IsNullOrWhiteSpace(row.ExtractedPath) || !File.Exists(row.ExtractedPath)) return;

        if (!MpvLibrary.IsAvailable())
        {
            ConfirmWindow.Alert(this, "需要 libmpv", "预览视频需要 libmpv 运行时，请先在插件中心安装。");
            return;
        }

        if (App.Runtime is not { } runtime) return;
        var preview = new VideoPreviewWindow(row.ExtractedPath, row.SceneName, runtime) { Owner = this };
        preview.ShowDialog();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
