using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DimensionalRadio.App.Views;

public enum UpdatePromptChoice
{
    Later,
    Download,
    IgnoreVersion
}

/// <summary>Markdown 文档弹窗：许可证、隐私政策、更新日志这类一整篇的，渲染成排版好的文档滚着看。</summary>
public partial class TextContentWindow : Window
{
    private bool _secondaryChosen;

    public TextContentWindow(string title, string content)
    {
        InitializeComponent();
        TitleText.Text = title;
        Viewer.Document = RenderMarkdown(content);
    }

    /// <summary>需要用户阅读并同意条款时使用：展示底部「取消 / 同意并安装」栏并返回确认结果。</summary>
    public static bool ShowConsent(Window? owner, string title, string content, string acceptText = "同意并安装")
    {
        var window = new TextContentWindow(title, content)
        {
            Width = 620,
            Height = 520
        };
        window.ConsentBar.Visibility = Visibility.Visible;
        window.AcceptButton.Content = acceptText;
        if (owner is not null) window.Owner = owner;

        return window.ShowDialog() == true;
    }

    /// <summary>发现新版本时使用：左下角「忽略此版本」，右下角「稍后再说 / 前往下载」。</summary>
    public static UpdatePromptChoice ShowUpdatePrompt(Window? owner, string title, string content)
    {
        var window = new TextContentWindow(title, content)
        {
            Width = 620,
            Height = 520
        };
        window.ConsentBar.Visibility = Visibility.Visible;
        window.ConsentHintText.Visibility = Visibility.Collapsed;
        window.SecondaryActionButton.Visibility = Visibility.Visible;
        window.CancelButton.Content = "稍后再说";
        window.AcceptButton.Content = "前往下载";
        if (owner is not null) window.Owner = owner;

        var accepted = window.ShowDialog() == true;
        if (window._secondaryChosen) return UpdatePromptChoice.IgnoreVersion;
        return accepted ? UpdatePromptChoice.Download : UpdatePromptChoice.Later;
    }

    /// <summary>MD 转 FlowDocument，样式贴当前主题：正文跟界面字体同色，标题分层，链接用强调色。</summary>
    internal static FlowDocument RenderMarkdown(string content)
    {
        var text = (Brush)Application.Current.FindResource("TextBrush");
        var accent = (Brush)Application.Current.FindResource("AccentBrush");
        var border = (Brush)Application.Current.FindResource("BorderBrush");
        var font = (FontFamily)Application.Current.FindResource("UiFont");

        Style Heading(double size) => new(typeof(Paragraph))
        {
            Setters =
            {
                new Setter(TextElement.FontFamilyProperty, font),
                new Setter(TextElement.FontSizeProperty, size),
                new Setter(TextElement.FontWeightProperty, FontWeights.SemiBold),
                new Setter(TextElement.ForegroundProperty, text),
                new Setter(Block.MarginProperty, new Thickness(0, 14, 0, 6))
            }
        };

        var markdown = new Markdown.Xaml.Markdown
        {
            DocumentStyle = new(typeof(FlowDocument))
            {
                Setters =
                {
                    new Setter(FlowDocument.FontFamilyProperty, font),
                    new Setter(FlowDocument.FontSizeProperty, 12.5),
                    new Setter(FlowDocument.ForegroundProperty, text)
                }
            },
            Heading1Style = Heading(19),
            Heading2Style = Heading(16),
            Heading3Style = Heading(14),
            Heading4Style = Heading(13),
            SeparatorStyle = new(typeof(Line))
            {
                Setters =
                {
                    new Setter(Shape.StrokeProperty, border),
                    new Setter(Shape.StrokeThicknessProperty, 1.0),
                    new Setter(FrameworkElement.MarginProperty, new Thickness(0, 6, 0, 6))
                }
            },
            LinkStyle = new(typeof(Hyperlink))
            {
                Setters = { new Setter(TextElement.ForegroundProperty, accent) }
            }
        };

        var document = markdown.Transform(content);
        document.PagePadding = new Thickness(0);

        // 统一收紧普通段落、分隔线与首行上边距，避免 Markdown.Xaml 默认大留白把标题和正文拉得太远。
        foreach (var block in document.Blocks)
        {
            if (block is Paragraph paragraph)
            {
                paragraph.LineHeight = 20;
                if (paragraph.Style is null) paragraph.Margin = new Thickness(0, 0, 0, 8);
            }
            else if (block is BlockUIContainer container)
            {
                container.Margin = new Thickness(0, 6, 0, 6);
            }
            else if (block is List list)
            {
                list.Margin = new Thickness(0, 0, 0, 8);
                foreach (var item in list.ListItems)
                    foreach (var inner in item.Blocks.OfType<Paragraph>())
                        inner.LineHeight = 20;
            }
        }

        if (document.Blocks.FirstBlock is { } first)
        {
            var m = first.Margin;
            first.Margin = new Thickness(m.Left, 0, m.Right, m.Bottom);
        }

        return document;
    }

    private void AcceptClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void SecondaryActionClicked(object sender, RoutedEventArgs e)
    {
        _secondaryChosen = true;
        DialogResult = false;
        Close();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
