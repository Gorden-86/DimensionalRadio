// 歌词偏移控制条：桌面上一颗小胶囊，加减 0.5 秒、一键归零。
// 无边框透明窗，不进任务栏、不抢焦点；位置可拖，拖过记在 plugins-data 里，下次启动回原地。
// 锁定后拖不动、右键不弹；锁钮悬停才浮现，点一下解锁。
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.LyricsOffset;

/// <summary>窗口位置的记忆。Manual 为真表示用户拖过，不再按默认落点摆。</summary>
internal sealed record PanelWindowMemory(double Left, double Top, bool Manual);

/// <summary>
/// 偏移控制胶囊。布局固定 [− 0.5] [数值] [+ 0.5] [归零]，点按钮写回 offset 设置，
/// 宿主落盘后喊 RefreshPanel 把新值同步回来。锁钮悬停浮现，照桌面频谱的规矩。
/// </summary>
internal sealed class OffsetPanelWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    /// <summary>偏移能调到的范围（秒），再大没意义。</summary>
    private const double OffsetLimit = 10;

    /// <summary>点一下按钮走多少秒。</summary>
    private const double Step = 0.5;

    private static readonly Brush CapsuleBackground = new SolidColorBrush(Color.FromArgb(0x8C, 0x14, 0x14, 0x18));
    private static readonly Brush CapsuleBorder = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ButtonBackground = new SolidColorBrush(Color.FromArgb(0x5C, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ButtonHoverBackground = new SolidColorBrush(Color.FromArgb(0x8E, 0xFF, 0xFF, 0xFF));

    private static readonly string MemoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "lyrics-offset-window.json");

    private readonly Action<string, string> _writeSetting;
    private readonly TextBlock _valueText = new()
    {
        FontSize = 15,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private Border? _lockButton;
    private readonly WindowChrome _chrome;

    private double _offset;
    private bool _locked;
    private bool _closed;
    private bool _placed;

    public OffsetPanelWindow(Func<string, string> readSetting, Action<string, string> writeSetting)
    {
        _writeSetting = writeSetting;
        _locked = readSetting("locked") is "1" or "true" or "True";

        // 无边框透明小胶囊；底子留一丝 alpha，防全透明像素被系统穿透。
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = 240;
        Height = 50;

        _chrome = new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        };
        WindowChrome.SetWindowChrome(this, _chrome);

        // 顺序：锁、减、数值、加、归零；四个钮统一 MDL2 图标，视觉才齐。
        _lockButton = RoundButton("\uE72E", "锁定位置", () => _writeSetting("locked", _locked ? "false" : "true"));
        var minus = RoundButton("\uE949", "提前 0.5 秒", () => Adjust(-Step));
        var plus = RoundButton("\uE710", "延后 0.5 秒", () => Adjust(Step));
        var reset = RoundButton("\uE777", "归零", () => WriteOffset(0));

        var capsule = new Border
        {
            Width = 224,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = CapsuleBackground,
            BorderBrush = CapsuleBorder,
            BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 24,
                ShadowDepth = 5,
                Direction = 270,
                Opacity = 0.3,
                Color = Colors.Black
            }
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        Grid.SetColumn(_lockButton, 0);
        Grid.SetColumn(minus, 1);
        Grid.SetColumn(_valueText, 2);
        Grid.SetColumn(plus, 3);
        Grid.SetColumn(reset, 4);
        row.Children.Add(_lockButton);
        row.Children.Add(minus);
        row.Children.Add(_valueText);
        row.Children.Add(plus);
        row.Children.Add(reset);
        capsule.Child = row;

        var root = new Grid();
        root.Children.Add(capsule);
        Content = root;

        // 拖动只认胶囊底（按钮自己吃掉点击）；锁定就是一块死面板。
        capsule.MouseLeftButtonDown += (_, _) =>
        {
            if (_locked) return;

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标按键已释放时 DragMove 会抛，忽略即可。
            }
            finally
            {
                Remember();
            }
        };

        MouseRightButtonUp += (_, _) =>
        {
            if (_locked) return;

            var menu = new ContextMenu();
            var pin = new MenuItem { Header = _pinToDesktop ? "取消固定于桌面" : "固定于桌面" };
            pin.Click += (_, _) => _writeSetting("pinToDesktop", _pinToDesktop ? "false" : "true");
            menu.Items.Add(pin);
            var exit = new MenuItem { Header = "退出" };
            exit.Click += (_, _) => _writeSetting("enabled", "false");
            menu.Items.Add(exit);
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        };

        PlaceInitial();
        _pinToDesktop = readSetting("pinToDesktop") is "1" or "true" or "True";
        Loaded += (_, _) => ApplyState(_offset, _locked, _pinToDesktop);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 工具窗口 + 不激活：不占任务栏，点了也不会把主程序抢到前台。
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        SetWindowLong(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
        _applyDesktopPin = PanelDesktopPin.Attach(this, () => _pinToDesktop);
    }

    private bool _pinToDesktop;
    private Action? _applyDesktopPin;

    // —— 宿主窗口注册表 ——
    public bool Locked => _locked;

    public PanelBounds Bounds => new(Left, Top, Width, Height);

    public void SetLocked(bool locked) => _writeSetting("locked", locked ? "true" : "false");

    /// <summary>宿主喊的重摆：偏移数值、锁定状态与桌面固定同步成设置里的最新值。</summary>
    public void ApplyState(double offset, bool locked, bool pinToDesktop = false)
    {
        if (_closed) return;

        _offset = offset;
        _locked = locked;
        _pinToDesktop = pinToDesktop;
        Topmost = !pinToDesktop;
        _applyDesktopPin?.Invoke();

        _valueText.Text = FormatOffset(offset);
        if (_lockButton?.Child is TextBlock lockGlyph)
        {
            lockGlyph.Text = locked ? "\uE785" : "\uE72E";
            _lockButton.ToolTip = locked ? "解锁位置" : "锁定位置";
        }
    }

    private void Adjust(double delta) => WriteOffset(Math.Clamp(_offset + delta, -OffsetLimit, OffsetLimit));

    private void WriteOffset(double value) =>
        _writeSetting("offset", value.ToString("0.##", CultureInfo.InvariantCulture));

    private static string FormatOffset(double value) =>
        value == 0 ? "0s" : $"{value.ToString("+0.##;-0.##", CultureInfo.InvariantCulture)}s";

    private Border RoundButton(string glyph, string tooltip, Action click, double size = 32)
    {
        var icon = new TextBlock
        {
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = Brushes.White,
            Text = glyph,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        var button = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = ButtonBackground,
            Child = icon,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        // 悬停提亮：直接换底色，加一段短透明度动画保证不生硬。
        button.MouseEnter += (_, _) =>
        {
            button.Background = ButtonHoverBackground;
            button.BeginAnimation(OpacityProperty, Fade(1));
        };
        button.MouseLeave += (_, _) =>
        {
            button.Background = ButtonBackground;
            button.BeginAnimation(OpacityProperty, Fade(0.92));
        };
        button.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            click();
        };

        return button;
    }

    private static DoubleAnimation Fade(double to) => new(to, new Duration(TimeSpan.FromMilliseconds(120)))
    {
        EasingFunction = new QuadraticEase()
    };

    /// <summary>有记忆用记忆，没有摆到工作区底部居中。</summary>
    private void PlaceInitial()
    {
        var memory = ReadMemory();
        if (memory is { Manual: true })
        {
            Left = memory.Left;
            Top = memory.Top;
            _placed = true;
            return;
        }

        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Bottom - Height - 60;
        _placed = true;
    }

    private void Remember()
    {
        if (_closed || !_placed) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(new PanelWindowMemory(Left, Top, Manual: true)));
        }
        catch (Exception)
        {
            // 位置记不住就记不住，下次回到默认落点，不值得弹错。
        }
    }

    private static PanelWindowMemory? ReadMemory()
    {
        try
        {
            if (!File.Exists(MemoryPath)) return null;
            return JsonSerializer.Deserialize<PanelWindowMemory>(File.ReadAllText(MemoryPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        Remember();
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
