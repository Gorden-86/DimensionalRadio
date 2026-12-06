using System.Windows;
using System.Windows.Controls;
using DimensionalRadio.Core.Storage;
using Microsoft.Win32;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 统一导入弹窗：支持直接粘贴 DR1 分享口令（自动预读剪贴板并实时预览），
/// 也可选择本地 .drpack 离线完整包或 .json 曲库包。
/// </summary>
public partial class ImportWorkPackWindow : Window
{
    public WorkPackManifest? ParsedManifest { get; private set; }
    public string? SelectedFilePath { get; private set; }

    public ImportWorkPackWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => TryPrefillFromClipboard();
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
            var bvRefs = scenes.Select(s => s.SourceRef).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToArray();

            PreviewTitle.Text = string.IsNullOrWhiteSpace(manifest.Name)
                ? manifest.Works[0].Name
                : manifest.Name;

            var detailParts = new List<string> { $"{workCount} 部作品", $"{trackCount} 首歌曲", $"{scenes.Length} 个场景" };
            if (bvRefs.Length > 0) detailParts.Add($"含 B 站源 {string.Join(" / ", bvRefs)}");
            if (scenes.Any(s => s.OffsetSeconds is not null)) detailParts.Add("含同步偏移");

            PreviewDetail.Text = string.Join(" · ", detailParts);
            PreviewCard.Visibility = Visibility.Visible;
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
