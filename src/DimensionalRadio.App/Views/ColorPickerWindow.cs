using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 调色板弹窗：色相条 + 明度彩度方板 + hex，Win11 那套的样子（深色卡片、圆角、滑块）。
/// 给插件的"自定义颜色"设置项用，选完把 hex 交回给调用方。
/// </summary>
public sealed class ColorPickerWindow : Window
{
    /// <summary>彩度方板和色相条都用这个宽度，窗口尺寸跟着它走。</summary>
    private const double BoardWidth = 232;
    private const double BoardHeight = 150;
    private const double HueBarHeight = 14;

    /// <summary>当前 HSV。hue 0-360，s/v 0-1，色相条和方板都围绕它转。</summary>
    private double _hue;
    private double _saturation;
    private double _value;

    private bool _syncingText;
    private bool _dragging;

    private readonly Rectangle _boardPointer = BuildPointer(14);
    private readonly Rectangle _huePointer = BuildPointer(10);
    private readonly Canvas _boardOverlay = new();
    private readonly Rectangle _hueBar = new();
    private readonly Border _preview = new();
    private readonly TextBox _hexBox = new();

    /// <summary>彩度方板底层"白→当前色相"的渐变，色相变了就换末端颜色。</summary>
    private LinearGradientBrush? _boardBaseFill;
    private double _boardHue = double.NaN;

    /// <summary>选好的颜色，带 # 的 hex（例如 #7DD3FC）。点了确定才有效。</summary>
    public string SelectedHex { get; private set; } = "#FFFFFF";

    public ColorPickerWindow(string initialHex)
    {
        Title = "选择颜色";
        Width = 292;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Transparent;
        AllowsTransparency = true;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var card = BuildCard();

        // 把初始 hex 拆成 HSV，指针和方板都落在对的格子上。
        var (h, s, v) = ParseHex(initialHex);
        _hue = h;
        _saturation = s;
        _value = v;

        Content = card;
        BuildBoard();
        SyncVisuals();

        // 尺寸定下来才能居中，Loaded 时机最稳。
        Loaded += (_, _) =>
        {
            if (Owner is null) return;

            Left = Owner.Left + (Owner.ActualWidth - ActualWidth) / 2;
            Top = Owner.Top + (Owner.ActualHeight - ActualHeight) / 2;
        };
    }

    /// <summary>深色圆角卡片：标题、方板、色相条、预览行、按钮行。</summary>
    private FrameworkElement BuildCard()
    {
        var title = new TextBlock
        {
            Text = "选择颜色",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(20, 16, 0, 0)
        };

        var boardHost = new Border
        {
            Width = BoardWidth,
            Height = BoardHeight,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(20, 14, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _boardOverlay
        };

        _hueBar.Width = BoardWidth;
        _hueBar.Height = HueBarHeight;
        _hueBar.RadiusX = 7;
        _hueBar.RadiusY = 7;
        _hueBar.Margin = new Thickness(20, 10, 0, 0);
        _hueBar.HorizontalAlignment = HorizontalAlignment.Left;
        _hueBar.Fill = BuildHueBrush();
        _hueBar.Cursor = Cursors.Hand;

        var previewRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(20, 14, 0, 0)
        };
        _preview.Width = 34;
        _preview.Height = 34;
        _preview.CornerRadius = new CornerRadius(8);
        _preview.BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        _preview.BorderThickness = new Thickness(1);
        previewRow.Children.Add(_preview);

        _hexBox.Width = 110;
        _hexBox.Height = 34;
        _hexBox.Margin = new Thickness(10, 0, 0, 0);
        _hexBox.VerticalContentAlignment = VerticalAlignment.Center;
        _hexBox.Background = new SolidColorBrush(Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
        _hexBox.Foreground = Brushes.White;
        _hexBox.BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        _hexBox.TextChanged += OnHexChanged;
        previewRow.Children.Add(_hexBox);

        var okButton = new Button
        {
            Content = "确定",
            Width = 88,
            Height = 32,
            Margin = new Thickness(0, 0, 10, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x2E, 0x6F, 0xE6)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        okButton.Click += (_, _) =>
        {
            SelectedHex = ToHex();
            DialogResult = true;
        };

        var cancelButton = new Button
        {
            Content = "取消",
            Width = 88,
            Height = 32,
            Background = new SolidColorBrush(Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        cancelButton.Click += (_, _) => DialogResult = false;

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 20, 16)
        };
        buttonRow.Children.Add(okButton);
        buttonRow.Children.Add(cancelButton);

        var stack = new StackPanel();
        stack.Children.Add(title);
        stack.Children.Add(boardHost);
        stack.Children.Add(_hueBar);
        stack.Children.Add(previewRow);
        stack.Children.Add(buttonRow);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x2B)),
            CornerRadius = new CornerRadius(14),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 28,
                ShadowDepth = 6,
                Opacity = 0.4
            }
        };
    }

    /// <summary>彩度方板：底层白→当前色相（横向），顶层透明→黑（纵向），指针落在 (s, v) 对应的点上。</summary>
    private void BuildBoard()
    {
        _boardBaseFill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            [
                new GradientStop(Colors.White, 0),
                new GradientStop(Colors.Red, 1)
            ]
        };
        var board = new Rectangle { Width = BoardWidth, Height = BoardHeight, RadiusX = 8, RadiusY = 8 };
        board.Fill = _boardBaseFill;
        board.Cursor = Cursors.Hand;
        board.MouseLeftButtonDown += BoardPointerDown;
        board.MouseMove += BoardPointerMove;
        board.MouseLeftButtonUp += (_, _) => _dragging = false;

        var shade = new Rectangle
        {
            Width = BoardWidth,
            Height = BoardHeight,
            RadiusX = 8,
            RadiusY = 8,
            Fill = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
                    new GradientStop(Colors.Black, 1)
                ]
            },
            IsHitTestVisible = false
        };

        _boardOverlay.Children.Add(board);
        _boardOverlay.Children.Add(shade);
        _boardOverlay.Children.Add(_boardPointer);
        _boardOverlay.Width = BoardWidth;
        _boardOverlay.Height = BoardHeight;

        _hueBar.MouseLeftButtonDown += HuePointerDown;
        _hueBar.MouseMove += HuePointerMove;
        _hueBar.MouseLeftButtonUp += (_, _) => _dragging = false;
    }

    private static Rectangle BuildPointer(double size) => new()
    {
        Width = size,
        Height = size,
        Fill = Brushes.Transparent,
        Stroke = Brushes.White,
        StrokeThickness = 2.5,
        IsHitTestVisible = false
    };

    private void BoardPointerDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        ((Rectangle)sender).CaptureMouse();
        UpdateFromBoard(e.GetPosition((Rectangle)sender));
    }

    private void BoardPointerMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;

        UpdateFromBoard(e.GetPosition((Rectangle)sender));
    }

    private void UpdateFromBoard(Point point)
    {
        _saturation = Math.Clamp(point.X / BoardWidth, 0, 1);
        _value = Math.Clamp(1 - point.Y / BoardHeight, 0, 1);
        SyncVisuals();
    }

    private void HuePointerDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _hueBar.CaptureMouse();
        UpdateFromHue(e.GetPosition(_hueBar));
    }

    private void HuePointerMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;

        UpdateFromHue(e.GetPosition(_hueBar));
    }

    private void UpdateFromHue(Point point)
    {
        _hue = Math.Clamp(point.X / BoardWidth, 0, 1) * 360;
        SyncVisuals();
    }

    /// <summary>hex 手输：能解析就照着挪指针，解析不了不动。</summary>
    private void OnHexChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingText) return;

        var (h, s, v) = ParseHex(_hexBox.Text);
        _hue = h;
        _saturation = s;
        _value = v;
        SyncVisuals(skipTextBox: true);
    }

    /// <summary>指针位置、预览、hex 全按当前 HSV 刷新一遍。</summary>
    private void SyncVisuals(bool skipTextBox = false)
    {
        Canvas.SetLeft(_boardPointer, _saturation * BoardWidth - 7);
        Canvas.SetTop(_boardPointer, (1 - _value) * BoardHeight - 7);
        Canvas.SetLeft(_huePointer, _hue / 360 * BoardWidth - 5);
        Canvas.SetTop(_huePointer, 1);

        if (_boardOverlay.Children.IndexOf(_huePointer) < 0)
        {
            _boardOverlay.Children.Add(_huePointer);
            Canvas.SetTop(_huePointer, 1);
        }

        // 换了色相才重画方板底层，拖明度彩度时不用动。
        if (_boardBaseFill is not null && Math.Abs(_hue - _boardHue) > 0.01)
        {
            _boardHue = _hue;
            _boardBaseFill.GradientStops[1].Color = HsvToColor(_hue, 1, 1);
        }

        var color = HsvToColor(_hue, _saturation, _value);
        _preview.Background = new SolidColorBrush(color);

        _syncingText = true;
        if (!skipTextBox) _hexBox.Text = ToHex();
        _syncingText = false;
    }

    private string ToHex()
    {
        var color = HsvToColor(_hue, _saturation, _value);
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    /// <summary>色相条的彩虹渐变，七个取样点把色环铺满。</summary>
    private static Brush BuildHueBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        for (var step = 0; step <= 6; step++)
        {
            brush.GradientStops.Add(new GradientStop(HsvToColor(step / 6d * 360, 1, 1), step / 6d));
        }

        return brush;
    }

    private static (double Hue, double Saturation, double Value) ParseHex(string? text)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(text) ? "#FFFFFF" : text.Trim());
            return RgbToHsv(color.R, color.G, color.B);
        }
        catch (FormatException)
        {
            return (0, 0, 1);
        }
    }

    private static (double Hue, double Saturation, double Value) RgbToHsv(byte r, byte g, byte b)
    {
        var rf = r / 255d;
        var gf = g / 255d;
        var bf = b / 255d;
        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var delta = max - min;

        var hue = delta == 0
            ? 0
            : max == rf
                ? (gf - bf) / delta % 6
                : max == gf
                    ? (bf - rf) / delta + 2
                    : (rf - gf) / delta + 4;
        hue *= 60;
        if (hue < 0) hue += 360;

        return (hue, max == 0 ? 0 : delta / max, max);
    }

    private static Color HsvToColor(double hue, double saturation, double value)
    {
        var chroma = value * saturation;
        var sector = hue / 60;
        var tail = chroma * (1 - Math.Abs(sector % 2 - 1));
        var (r, g, b) = ((int)sector) switch
        {
            0 => (chroma, tail, 0d),
            1 => (tail, chroma, 0d),
            2 => (0d, chroma, tail),
            3 => (0d, tail, chroma),
            4 => (tail, 0d, chroma),
            _ => (chroma, 0d, tail)
        };
        var offset = value - chroma;

        return Color.FromRgb(
            (byte)Math.Round((r + offset) * 255),
            (byte)Math.Round((g + offset) * 255),
            (byte)Math.Round((b + offset) * 255));
    }
}
