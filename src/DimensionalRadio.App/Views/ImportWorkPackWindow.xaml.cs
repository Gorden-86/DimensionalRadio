using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using Microsoft.Win32;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 统一导入弹窗：支持直接粘贴 DR1 分享口令（自动预读剪贴板并实时预览），
/// 也可选择本地 .drpack 离线完整包或 .json 曲库包。
/// 若已安装视频源插件且口令包含 BV 号，会通过插件异步拉取最多 10 张封面堆叠预览，支持滚轮或点击翻看。
/// </summary>
public partial class ImportWorkPackWindow : Window
{
    private const int MaxCoverPreviews = 10;
    private static readonly IEasingFunction CoverEase = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly HttpClient CoverHttp = CreateCoverClient();

    private sealed record CoverPreviewItem(
        string VideoRef,
        string SourceName,
        string Title,
        string Author,
        string Duration,
        ImageSource? Image,
        string? LocalAssetPath = null,
        bool IsMoreCard = false);

    private readonly List<CoverPreviewItem> _previews = [];
    private CancellationTokenSource? _coverCts;
    private WorkPackManifest? _previewManifest;
    private string? _tempExtractDir;
    private string _summaryLine = string.Empty;
    private int _totalVideoRefs;
    private int _previewIndex;
    private bool _hasBrowsedStack;

    public WorkPackManifest? ParsedManifest { get; private set; }
    public string? SelectedFilePath { get; private set; }
    public bool OverwriteConflicts => ConflictOverwriteRadio.IsChecked == true;

    public ImportWorkPackWindow(string? detectedShareCode = null, string? detectedPackFilePath = null)
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            CancelCoverLoad();
            CleanupTempExtractDir();
        };

        if (!string.IsNullOrWhiteSpace(detectedPackFilePath))
        {
            // 拖入 .drpack / .json 文件预览确认模式：与剪贴板口令确认窗保持一致。
            var isOfflinePack = detectedPackFilePath.EndsWith(WorkPackService.FullExtension, StringComparison.OrdinalIgnoreCase);
            Title = isOfflinePack ? "检测到离线作品包" : "检测到作品包";
            PasteLabel.Visibility = Visibility.Collapsed;
            CodeInput.Visibility = Visibility.Collapsed;
            BrowseFileButton.Visibility = Visibility.Collapsed;
            PreviewCard.Margin = new Thickness(0);
            CancelButton.Content = "忽略";
            ConfirmButton.Content = "立即导入";

            if (WorkPackService.TryInspectPackFile(detectedPackFilePath, out var manifest, out var error) && manifest is not null)
            {
                SelectedFilePath = detectedPackFilePath;
                ApplyManifestPreview(manifest);
            }
            else
            {
                PreviewCard.Visibility = Visibility.Collapsed;
                ErrorText.Text = error ?? "作品包格式无效";
                ErrorText.Visibility = Visibility.Visible;
                ConfirmButton.IsEnabled = false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(detectedShareCode))
        {
            // 剪贴板自动识别模式：直出带封面的口令预览卡，隐藏手动粘贴框与本地文件按钮。
            Title = "检测到分享口令";
            PasteLabel.Visibility = Visibility.Collapsed;
            CodeInput.Visibility = Visibility.Collapsed;
            BrowseFileButton.Visibility = Visibility.Collapsed;
            PreviewCard.Margin = new Thickness(0);
            CancelButton.Content = "忽略";
            ConfirmButton.Content = "立即导入";
            CodeInput.Text = detectedShareCode.Trim();
        }
        else
        {
            Loaded += (_, _) => TryPrefillFromClipboard();
        }
    }

    private void TryPrefillFromClipboard()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var clip = Clipboard.GetText();
            if (WorkPackService.TryParseShareCode(clip, out _, out _))
                CodeInput.Text = clip.Trim();
        }
        catch
        {
            // 剪贴板可能被其他进程短暂占用，忽略即可。
        }
    }

    private void OnCodeChanged(object sender, TextChangedEventArgs e)
    {
        CancelCoverLoad();
        ResetCoverPreview();

        var text = CodeInput.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ParsedManifest = null;
            PreviewCard.Visibility = Visibility.Collapsed;
            ErrorText.Visibility = Visibility.Collapsed;
            ConfirmButton.IsEnabled = false;
            return;
        }

        if (WorkPackService.TryParseShareCode(text, out var manifest, out var error) && manifest is not null)
        {
            ParsedManifest = manifest;
            ApplyManifestPreview(manifest);
        }
        else
        {
            ParsedManifest = null;
            PreviewCard.Visibility = Visibility.Collapsed;
            ErrorText.Text = error ?? "口令无效";
            ErrorText.Visibility = Visibility.Visible;
            ConfirmButton.IsEnabled = false;
        }
    }

    private void ApplyManifestPreview(WorkPackManifest manifest)
    {
        _previewManifest = manifest;
        ErrorText.Visibility = Visibility.Collapsed;
        ConfirmButton.IsEnabled = true;

        var workCount = manifest.Works.Count;
        var trackCount = manifest.Works.Sum(w => w.Tracks.Count);
        var scenes = manifest.Works.SelectMany(w => w.Scenes).ToArray();
        var assetCount = scenes.Count(s => !string.IsNullOrWhiteSpace(s.AssetFile));
        var bvRefs = scenes
            .Select(s => s.SourceRef)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        PreviewTitle.Text = string.IsNullOrWhiteSpace(manifest.Name)
            ? manifest.Works[0].Name
            : manifest.Name;

        var baseParts = new List<string> { $"{workCount} 部作品", $"{trackCount} 首歌曲", $"{scenes.Length} 个场景" };
        if (assetCount > 0) baseParts.Add($"含 {assetCount} 个离线素材");
        if (scenes.Any(s => s.OffsetSeconds is not null)) baseParts.Add("含同步偏移");
        _summaryLine = string.Join(" · ", baseParts);

        var footerParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(manifest.Author)) footerParts.Add($"离线包作者：{manifest.Author.Trim()}");
        if (!string.IsNullOrWhiteSpace(manifest.Version)) footerParts.Add($"版本：{manifest.Version.Trim()}");
        if (footerParts.Count > 0 && BrowseFileButton.Visibility != Visibility.Visible)
        {
            PackMetaFooterText.Text = string.Join(" · ", footerParts);
            PackMetaFooterText.ToolTip = PackMetaFooterText.Text;
            PackMetaFooterText.Visibility = Visibility.Visible;
        }
        else
        {
            PackMetaFooterText.Visibility = Visibility.Collapsed;
        }

        PreviewDetail.Text = bvRefs.Length > 0
            ? $"{_summaryLine}\n视频源：{string.Join(" / ", bvRefs.Take(3))}{(bvRefs.Length > 3 ? $" 等 {bvRefs.Length} 个" : string.Empty)}"
            : _summaryLine;
        PreviewDetail.ToolTip = null;
        PreviewCard.Visibility = Visibility.Visible;

        // 冲突检测：仅当本地已有同名场景且本地文件存在时展示覆盖/保留选项，无冲突直接静默合并。
        var conflicts = App.Runtime is { } runtime
            ? WorkPackService.FindSceneConflicts(runtime.Library, manifest)
            : [];
        if (conflicts.Count > 0)
        {
            var names = string.Join("、", conflicts.Take(3).Select(c => $"「{c.SceneName}」"));
            var more = conflicts.Count > 3 ? $" 等 {conflicts.Count} 个" : string.Empty;
            ConflictSummaryText.Text = $"检测到同名场景冲突：{names}{more}";
            ConflictSkipRadio.IsChecked = true;
            ConflictPanel.Visibility = Visibility.Visible;
        }
        else
        {
            ConflictPanel.Visibility = Visibility.Collapsed;
        }

        // 离线 .drpack 优先直接从包内素材抽帧并支持滚轮/点击切换预览；超过 10 个时第 10 张为「查看全部详情」入口。
        var assetScenes = scenes.Where(s => !string.IsNullOrWhiteSpace(s.AssetFile)).ToArray();
        if (!string.IsNullOrWhiteSpace(SelectedFilePath) &&
            assetScenes.Length > 0 &&
            (SelectedFilePath.EndsWith(WorkPackService.FullExtension, StringComparison.OrdinalIgnoreCase) ||
             SelectedFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            _totalVideoRefs = assetScenes.Length;
            var takeCount = assetScenes.Length > MaxCoverPreviews ? MaxCoverPreviews - 1 : assetScenes.Length;
            _ = LoadOfflineAssetPreviewsAsync(SelectedFilePath, assetScenes.Take(takeCount).ToArray(), hasMore: assetScenes.Length > MaxCoverPreviews);
        }
        else if (bvRefs.Length > 0)
        {
            _totalVideoRefs = bvRefs.Length;
            var takeCount = bvRefs.Length > MaxCoverPreviews ? MaxCoverPreviews - 1 : bvRefs.Length;
            _ = LoadVideoCoverPreviewsAsync(bvRefs.Take(takeCount).ToArray(), hasMore: bvRefs.Length > MaxCoverPreviews);
        }
    }

    private async Task LoadOfflineAssetPreviewsAsync(string packPath, WorkPackScene[] assetScenes, bool hasMore)
    {
        var cts = new CancellationTokenSource();
        _coverCts = cts;
        var tempDir = EnsureTempExtractDir();

        foreach (var scene in assetScenes)
        {
            if (cts.IsCancellationRequested) return;
            var assetEntry = scene.AssetFile;
            if (string.IsNullOrWhiteSpace(assetEntry)) continue;

            try
            {
                var extracted = await Task.Run(() => WorkPackService.ExtractAssetToTemp(packPath, assetEntry, tempDir), cts.Token);
                if (cts.IsCancellationRequested || string.IsNullOrWhiteSpace(extracted) || !File.Exists(extracted))
                    continue;

                var bitmap = await Task.Run(() => BuildLocalPreviewBitmap(extracted), cts.Token);
                if (cts.IsCancellationRequested || bitmap is null) continue;

                _previews.Add(new CoverPreviewItem(
                    scene.SourceRef ?? Path.GetFileName(extracted),
                    "离线包",
                    scene.Name,
                    string.Empty,
                    string.Empty,
                    bitmap,
                    extracted));

                UpdateCoverStackUi(animate: false, direction: 0);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }
        }

        if (!cts.IsCancellationRequested && hasMore)
        {
            _previews.Add(new CoverPreviewItem(
                string.Empty, "全部场景", $"查看全部（共 {_totalVideoRefs} 个）",
                string.Empty, "查看详情", null, IsMoreCard: true));
            UpdateCoverStackUi(animate: false, direction: 0);
        }
    }

    private string EnsureTempExtractDir()
    {
        _tempExtractDir ??= Path.Combine(Path.GetTempPath(), "DimensionalRadio", "pack-preview", Guid.NewGuid().ToString("N"));
        return _tempExtractDir;
    }

    private void OpenScenesDetail()
    {
        if (_previewManifest is null) return;
        var detail = new PackScenesDetailWindow(_previewManifest, SelectedFilePath, EnsureTempExtractDir())
        {
            Owner = this
        };
        detail.ShowDialog();
    }

    private static ImageSource? BuildLocalPreviewBitmap(string assetPath)
    {
        var ext = Path.GetExtension(assetPath).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif")
            return LoadBitmapFromFile(assetPath);

        return ShellVideoInfo.TryGetThumbnail(assetPath, 320, 180);
    }

    private static BitmapImage? LoadBitmapFromFile(string path)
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

    private void PreviewVideoClicked(object sender, RoutedEventArgs e)
    {
        if (_previews.Count == 0 || _previewIndex >= _previews.Count) return;
        var current = _previews[_previewIndex];
        if (current.IsMoreCard)
        {
            OpenScenesDetail();
            return;
        }
        if (string.IsNullOrWhiteSpace(current.LocalAssetPath) || !File.Exists(current.LocalAssetPath)) return;

        if (!MpvLibrary.IsAvailable())
        {
            ConfirmWindow.Alert(this, "需要 libmpv", "预览视频需要 libmpv 运行时，请先在插件中心安装。");
            return;
        }

        if (App.Runtime is not { } runtime) return;
        var preview = new VideoPreviewWindow(current.LocalAssetPath, current.Title, runtime) { Owner = this };
        preview.ShowDialog();
    }

    private void CleanupTempExtractDir()
    {
        var dir = _tempExtractDir;
        _tempExtractDir = null;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private async Task LoadVideoCoverPreviewsAsync(string[] videoRefs, bool hasMore = false)
    {
        var plugins = App.Host?.Loaded.OfType<IVideoPanelPlugin>().ToArray() ?? [];
        if (plugins.Length == 0) return;

        var cts = new CancellationTokenSource();
        _coverCts = cts;
        var foundAny = false;
        var hadNetworkError = false;

        foreach (var videoRef in videoRefs)
        {
            if (cts.IsCancellationRequested) return;

            foreach (var plugin in plugins)
            {
                if (cts.IsCancellationRequested) return;

                try
                {
                    var results = await plugin.SearchAsync(videoRef, cts.Token);
                    if (cts.IsCancellationRequested) return;

                    // 严格按视频编号精确匹配，避免目标视频失效时误取搜索接口返回的不相关推荐视频。
                    var matched = results.FirstOrDefault(v => string.Equals(v.Id, videoRef, StringComparison.OrdinalIgnoreCase));
                    if (matched is null) continue;

                    foundAny = true;
                    if (string.IsNullOrWhiteSpace(matched.CoverUrl)) break;

                    var bitmap = await DownloadCoverBitmapAsync(matched.CoverUrl, cts.Token);
                    if (cts.IsCancellationRequested || bitmap is null) break;

                    _previews.Add(new CoverPreviewItem(
                        videoRef,
                        ResolveSourceDisplayName(plugin.Name),
                        matched.Title ?? string.Empty,
                        matched.Author ?? string.Empty,
                        matched.Duration ?? string.Empty,
                        bitmap));

                    // 首张一到立刻渲染，后续卡片陆续入堆并刷新堆叠层次与角标。
                    UpdateCoverStackUi(animate: false, direction: 0);
                    break;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    hadNetworkError = true;
                }
            }
        }

        if (!cts.IsCancellationRequested && hasMore)
        {
            _previews.Add(new CoverPreviewItem(
                string.Empty, "全部场景", $"查看全部（共 {_totalVideoRefs} 个）",
                string.Empty, "查看详情", null, IsMoreCard: true));
            UpdateCoverStackUi(animate: false, direction: 0);
        }

        if (!cts.IsCancellationRequested && !foundAny && !hadNetworkError && videoRefs.Length == 1)
        {
            PreviewDetail.Text = $"{_summaryLine}\n视频源：{videoRefs[0]}（可能已失效，导入后可重选视频）";
        }
    }

    private static string ResolveSourceDisplayName(string? pluginName)
    {
        var name = (pluginName ?? string.Empty).Trim();
        if (name.EndsWith("视频源", StringComparison.Ordinal) && name.Length > 3)
            name = name[..^3].Trim();
        return string.IsNullOrWhiteSpace(name) ? "视频源" : name;
    }

    private void OnCoverMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_previews.Count <= 1) return;
        e.Handled = true;
        StepPreview(e.Delta < 0 ? 1 : -1);
    }

    private void OnCoverClicked(object sender, MouseButtonEventArgs e)
    {
        if (_previews.Count == 0) return;
        if (_previewIndex < _previews.Count && _previews[_previewIndex].IsMoreCard)
        {
            e.Handled = true;
            OpenScenesDetail();
            return;
        }
        if (_previews.Count <= 1) return;
        e.Handled = true;
        StepPreview(1);
    }

    private void StepPreview(int delta)
    {
        if (_previews.Count <= 1) return;
        _hasBrowsedStack = true;
        _previewIndex = (_previewIndex + delta + _previews.Count) % _previews.Count;
        UpdateCoverStackUi(animate: true, direction: delta > 0 ? 1 : -1);
    }

    private void UpdateCoverStackUi(bool animate, int direction)
    {
        if (_previews.Count == 0) return;

        if (_previewIndex >= _previews.Count) _previewIndex = 0;
        var current = _previews[_previewIndex];

        PreviewCoverFrame.Visibility = Visibility.Visible;
        PreviewCoverFrame.Cursor = _previews.Count > 1 ? Cursors.Hand : Cursors.Arrow;
        StackBack1.Visibility = _previews.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        StackBack2.Visibility = _previews.Count >= 3 ? Visibility.Visible : Visibility.Collapsed;

        PreviewCoverImage.Source = current.Image;
        if (animate)
        {
            var duration = TimeSpan.FromMilliseconds(180);
            PreviewCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, duration) { EasingFunction = CoverEase });
            PreviewCoverSlide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(direction * 14, 0, duration) { EasingFunction = CoverEase });
        }

        if (current.IsMoreCard)
        {
            PreviewDurationText.Text = "点击查看详情";
            PreviewDurationBadge.Visibility = Visibility.Visible;
            PreviewDetail.Text = $"{_summaryLine}\n共 {_totalVideoRefs} 个场景，点击封面或下方按钮查看全部";
            PreviewVideoButton.Content = $"查看全部（{_totalVideoRefs}）";
            PreviewVideoButton.Visibility = Visibility.Visible;
        }
        else
        {
            if (_previews.Count > 1)
            {
                var badgeCount = Math.Max(_totalVideoRefs, _previews.Count);
                PreviewDurationText.Text = _hasBrowsedStack
                    ? $"{_previewIndex + 1}/{_previews.Count}"
                    : $"+{badgeCount}";
                PreviewDurationBadge.Visibility = Visibility.Visible;
            }
            else if (!string.IsNullOrWhiteSpace(current.Duration))
            {
                PreviewDurationText.Text = current.Duration;
                PreviewDurationBadge.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewDurationBadge.Visibility = Visibility.Collapsed;
            }

            if (!string.IsNullOrWhiteSpace(current.Author))
            {
                PreviewDetail.Text = $"{_summaryLine}\n引用视频：{current.SourceName} · {current.Author}";
            }
            else if (!string.IsNullOrWhiteSpace(current.LocalAssetPath))
            {
                PreviewDetail.Text = $"{_summaryLine}\n当前预览：{current.Title}";
            }

            var canPlayVideo = !string.IsNullOrWhiteSpace(current.LocalAssetPath) && IsVideoAsset(current.LocalAssetPath);
            PreviewVideoButton.Content = "预览包内视频";
            PreviewVideoButton.Visibility = canPlayVideo ? Visibility.Visible : Visibility.Collapsed;
        }

        var baseTip = string.IsNullOrWhiteSpace(current.Title)
            ? current.VideoRef
            : $"{current.Title}（{current.VideoRef}）";
        PreviewDetail.ToolTip = baseTip;
        var stackHint = _totalVideoRefs > MaxCoverPreviews
            ? $"滚轮或点击切换预览（{_previewIndex + 1}/{_previews.Count}，共 {_totalVideoRefs} 个视频源）"
            : $"滚轮或点击切换预览（{_previewIndex + 1}/{_previews.Count}）";
        PreviewCoverFrame.ToolTip = _previews.Count > 1
            ? $"{baseTip}\n{stackHint}"
            : baseTip;
    }

    private static async Task<BitmapImage?> DownloadCoverBitmapAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");

        using var response = await CoverHttp.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length == 0) return null;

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

    private void ResetCoverPreview()
    {
        _previews.Clear();
        _totalVideoRefs = 0;
        _previewIndex = 0;
        _hasBrowsedStack = false;
        PreviewCoverImage.BeginAnimation(OpacityProperty, null);
        PreviewCoverSlide.BeginAnimation(TranslateTransform.XProperty, null);
        PreviewCoverImage.Opacity = 1;
        PreviewCoverSlide.X = 0;
        PreviewCoverImage.Source = null;
        PreviewDurationText.Text = string.Empty;
        PreviewDurationBadge.Visibility = Visibility.Collapsed;
        StackBack1.Visibility = Visibility.Collapsed;
        StackBack2.Visibility = Visibility.Collapsed;
        PreviewCoverFrame.Visibility = Visibility.Collapsed;
        PreviewCoverFrame.ToolTip = null;
        PreviewVideoButton.Visibility = Visibility.Collapsed;
        ConflictPanel.Visibility = Visibility.Collapsed;
        PackMetaFooterText.Visibility = Visibility.Collapsed;
    }

    private static bool IsVideoAsset(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" or ".wmv";
    }

    private void CancelCoverLoad()
    {
        _coverCts?.Cancel();
        _coverCts?.Dispose();
        _coverCts = null;
    }

    private static HttpClient CreateCoverClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    private void BrowseFileClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择作品包或场景包",
            Filter = "次元电台作品包|*.drpack;*.drscene.json;*.json;*.zip|所有文件|*.*"
        };

        if (dialog.ShowDialog(this) != true) return;

        SelectedFilePath = dialog.FileName;
        ParsedManifest = null;
        DialogResult = true;
        Close();
    }

    private void ImportCodeClicked(object sender, RoutedEventArgs e)
    {
        if (ParsedManifest is null && string.IsNullOrWhiteSpace(SelectedFilePath)) return;
        DialogResult = true;
        Close();
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
