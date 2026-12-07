using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core.Storage;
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
        string Title,
        string Author,
        string Duration,
        BitmapImage Image);

    private readonly List<CoverPreviewItem> _previews = [];
    private CancellationTokenSource? _coverCts;
    private string _summaryLine = string.Empty;
    private int _totalVideoRefs;
    private int _previewIndex;
    private bool _hasBrowsedStack;

    public WorkPackManifest? ParsedManifest { get; private set; }
    public string? SelectedFilePath { get; private set; }

    public ImportWorkPackWindow(string? detectedShareCode = null)
    {
        InitializeComponent();
        Closed += (_, _) => CancelCoverLoad();

        if (!string.IsNullOrWhiteSpace(detectedShareCode))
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
            ErrorText.Visibility = Visibility.Collapsed;
            ConfirmButton.IsEnabled = true;

            var workCount = manifest.Works.Count;
            var trackCount = manifest.Works.Sum(w => w.Tracks.Count);
            var scenes = manifest.Works.SelectMany(w => w.Scenes).ToArray();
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
            if (scenes.Any(s => s.OffsetSeconds is not null)) baseParts.Add("含同步偏移");
            _summaryLine = string.Join(" · ", baseParts);

            PreviewDetail.Text = bvRefs.Length > 0
                ? $"{_summaryLine}\nB 站源：{string.Join(" / ", bvRefs.Take(3))}{(bvRefs.Length > 3 ? $" 等 {bvRefs.Length} 个" : string.Empty)}"
                : _summaryLine;
            PreviewDetail.ToolTip = null;
            PreviewCard.Visibility = Visibility.Visible;

            if (bvRefs.Length > 0)
            {
                _totalVideoRefs = bvRefs.Length;
                _ = LoadVideoCoverPreviewsAsync(bvRefs.Take(MaxCoverPreviews).ToArray());
            }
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

    private async Task LoadVideoCoverPreviewsAsync(string[] videoRefs)
    {
        var plugin = App.Host?.Loaded.OfType<IVideoPanelPlugin>().FirstOrDefault();
        if (plugin is null) return;

        var cts = new CancellationTokenSource();
        _coverCts = cts;
        var foundAny = false;
        var hadNetworkError = false;

        foreach (var videoRef in videoRefs)
        {
            if (cts.IsCancellationRequested) return;

            try
            {
                var results = await plugin.SearchAsync(videoRef, cts.Token);
                if (cts.IsCancellationRequested) return;

                // 严格按 BV 号精确匹配，避免目标视频失效时误取搜索接口返回的不相关推荐视频。
                var matched = results.FirstOrDefault(v => string.Equals(v.Id, videoRef, StringComparison.OrdinalIgnoreCase));
                if (matched is null) continue;

                foundAny = true;
                if (string.IsNullOrWhiteSpace(matched.CoverUrl)) continue;

                var bitmap = await DownloadCoverBitmapAsync(matched.CoverUrl, cts.Token);
                if (cts.IsCancellationRequested || bitmap is null) continue;

                _previews.Add(new CoverPreviewItem(
                    videoRef,
                    matched.Title ?? string.Empty,
                    matched.Author ?? string.Empty,
                    matched.Duration ?? string.Empty,
                    bitmap));

                // 首张一到立刻渲染，后续卡片陆续入堆并刷新堆叠层次与角标。
                UpdateCoverStackUi(animate: false, direction: 0);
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

        if (!cts.IsCancellationRequested && !foundAny && !hadNetworkError && videoRefs.Length == 1)
        {
            PreviewDetail.Text = $"{_summaryLine}\nB 站源：{videoRefs[0]}（可能已失效，导入后可重选视频）";
        }
    }

    private void OnCoverMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_previews.Count <= 1) return;
        e.Handled = true;
        StepPreview(e.Delta < 0 ? 1 : -1);
    }

    private void OnCoverClicked(object sender, MouseButtonEventArgs e)
    {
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
            PreviewDetail.Text = $"{_summaryLine}\nB 站 @{current.Author}";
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
        if (ParsedManifest is null) return;
        DialogResult = true;
        Close();
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
