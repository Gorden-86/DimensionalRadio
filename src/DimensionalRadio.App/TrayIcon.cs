using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>
/// 托盘图标。关掉窗口只是把界面收起来，程序留在后台继续放壁纸；
/// 想真的退出走托盘菜单，或者主界面里的退出按钮。
/// 图标直接用 exe 自己那张，不用额外维护一份图片。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int WmTray = 0x0400 + 2;
    private const int WmLButtonDoubleClick = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const int NifMessage = 0x1;
    private const int NifIcon = 0x2;
    private const int NifTip = 0x4;

    private const int NimAdd = 0;
    private const int NimModify = 1;
    private const int NimDelete = 2;

    private const int IdiApplication = 32512;

    private readonly HwndSource _source;
    private readonly IntPtr _icon;
    private readonly bool _ownsIcon;
    private readonly int _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private NotifyIconData _data;
    private bool _added;
    private Window? _activeMenu;
    private Border? _activeCard;
    private TranslateTransform? _activeSlide;
    private bool _closingMenu;

    public TrayIcon()
    {
        // 0×0 的隐藏窗口，只用来收托盘图标的消息。
        _source = new HwndSource(new HwndSourceParameters("DimensionalRadioTray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        });
        _source.AddHook(OnMessage);

        (_icon, _ownsIcon) = LoadAppIcon();

        _data = new NotifyIconData
        {
            hWnd = _source.Handle,
            uID = 1,
            uFlags = NifIcon | NifTip | NifMessage,
            uCallbackMessage = WmTray,
            hIcon = _icon,
            szTip = "次元电台",
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        _data.cbSize = Marshal.SizeOf<NotifyIconData>();

        _added = Shell_NotifyIcon(NimAdd, ref _data);
        if (!_added) RadioLog.Warn("托盘图标没挂上，可能是资源管理器还没准备好");
    }

    /// <summary>第一次收进托盘时给个提示，不然用户以为程序关了。</summary>
    public void NotifyHidden()
    {
        if (!_added) return;

        var data = _data;
        data.uFlags = NifMessage | 0x10; // NIF_INFO
        data.szInfoTitle = "次元电台";
        data.szInfo = "程序正在后台运行，点托盘图标可以打开。";
        data.dwInfoFlags = 1; // NIIF_INFO
        Shell_NotifyIcon(NimModify, ref data);
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 资源管理器重启后托盘会被清空，它会广播这条消息，收到就重新挂一次。
        if (message == _taskbarCreated)
        {
            _added = Shell_NotifyIcon(NimAdd, ref _data);
            handled = true;
            return IntPtr.Zero;
        }

        if (message != WmTray) return IntPtr.Zero;

        switch (lParam.ToInt32())
        {
            case WmLButtonDoubleClick:
                ShowMain();
                handled = true;
                break;

            case WmRButtonUp:
                ShowMenu();
                handled = true;
                break;
        }

        return IntPtr.Zero;
    }

    private static void ShowMain()
    {
        if (Application.Current.MainWindow is MainWindow window) window.ShowFromTray();
    }

    private void ShowMenu()
    {
        CloseActiveMenu(immediate: true);

        var items = new StackPanel();

        void AddItem(string glyph, string label, Action action, bool accentIcon = true)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 8, 16, 8),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };

            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12.5,
                Width = 20,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource(accentIcon ? "AccentBrush" : "MutedBrush")
            });
            content.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource("TextBrush")
            });
            row.Child = content;

            row.MouseEnter += (_, _) => row.Background = (Brush)Application.Current.FindResource("HoverBrush");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) =>
            {
                CloseActiveMenu();
                action();
            };
            items.Children.Add(row);
        }

        void AddSeparator()
        {
            items.Children.Add(new Rectangle
            {
                Height = 1,
                Margin = new Thickness(8, 4, 8, 4),
                Fill = (Brush)Application.Current.FindResource("BorderBrush"),
                Opacity = 0.7
            });
        }

        AddItem("\uE8A7", "打开次元电台", ShowMain);

        if (App.Runtime is { } runtime && (runtime.State.CurrentScene is not null || runtime.IsWallpaperManuallyPaused))
        {
            AddSeparator();
            AddItem(
                runtime.IsWallpaperManuallyPaused ? "\uE768" : "\uE769",
                runtime.IsWallpaperManuallyPaused ? "恢复壁纸" : "暂停壁纸",
                () => runtime.ToggleWallpaperPaused());
        }

        // 纳入统一管理的桌面挂件在这里一键隐藏或锁定，指令逐窗下发到插件。
        if (App.Host is { } host)
        {
            var hasPanels = host.PanelWindowSnapshots().Count > 0 || host.DesktopPanels.Count > 0 || host.PanelsTemporarilyHidden;
            if (hasPanels)
            {
                AddSeparator();
                AddItem(
                    host.PanelsTemporarilyHidden ? "\uE890" : "\uED1A",
                    host.PanelsTemporarilyHidden ? "显示全部挂件" : "隐藏全部挂件",
                    () => host.ToggleAllPanelsHidden());

                if (host.PanelWindowSnapshots().Count > 0)
                {
                    AddItem("\uE72E", "锁定全部挂件", () => host.SetAllPanelsLocked(true));
                    AddItem("\uE785", "解锁全部挂件", () => host.SetAllPanelsLocked(false));
                }
            }
        }

        AddSeparator();
        AddItem("\uE7E8", "退出", () =>
        {
            if (Application.Current.MainWindow is MainWindow window) window.Exit();
            else Application.Current.Shutdown();
        }, accentIcon: false);

        var slide = new TranslateTransform(0, 10);
        var card = new Border
        {
            MinWidth = 176,
            Margin = new Thickness(12),
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(12),
            Background = (Brush)Application.Current.FindResource("PanelBrush"),
            BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            RenderTransform = slide,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.32,
                Color = Colors.Black
            },
            Child = items
        };

        var popup = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            Content = card
        };

        popup.Deactivated += (_, _) => CloseActiveMenu();
        popup.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) CloseActiveMenu();
        };
        popup.Loaded += (_, _) =>
        {
            PositionMenuAtCursor(popup);

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(160);
            card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, duration) { EasingFunction = ease });

            var hwnd = new WindowInteropHelper(popup).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            popup.Activate();
        };

        _activeMenu = popup;
        _activeCard = card;
        _activeSlide = slide;
        _closingMenu = false;
        popup.Show();
    }

    private void CloseActiveMenu(bool immediate = false)
    {
        if (_activeMenu is null || _closingMenu) return;

        var menu = _activeMenu;
        var card = _activeCard;
        var slide = _activeSlide;
        _closingMenu = true;

        if (immediate || card is null || slide is null || !menu.IsVisible)
        {
            _activeMenu = null;
            _activeCard = null;
            _activeSlide = null;
            _closingMenu = false;
            try { menu.Close(); } catch { }
            return;
        }

        // 退场期间立刻禁点击，丝滑下沉淡出后再真正关闭窗口。
        menu.IsHitTestVisible = false;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var duration = TimeSpan.FromMilliseconds(120);

        var fade = new DoubleAnimation(card.Opacity, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (ReferenceEquals(_activeMenu, menu))
            {
                _activeMenu = null;
                _activeCard = null;
                _activeSlide = null;
                _closingMenu = false;
            }
            try { menu.Close(); } catch { }
        };

        card.BeginAnimation(UIElement.OpacityProperty, fade);
        slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(slide.Y, 8, duration) { EasingFunction = ease });
    }

    private static void PositionMenuAtCursor(Window menu)
    {
        if (!GetCursorPos(out var pt)) return;

        var dpi = VisualTreeHelper.GetDpi(menu);
        var x = pt.X / dpi.DpiScaleX;
        var y = pt.Y / dpi.DpiScaleY;
        var area = SystemParameters.WorkArea;
        var w = menu.ActualWidth;
        var h = menu.ActualHeight;

        // 默认在光标左上方展开（贴合底部任务栏托盘），放不下再自动翻向另一侧。
        var left = x + w <= area.Right ? x - 12 : x - w + 12;
        var top = y - h >= area.Top ? y - h + 6 : y - 6;

        menu.Left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - w));
        menu.Top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - h));
    }

    private static (IntPtr Icon, bool Owns) LoadAppIcon()
    {
        var path = Environment.ProcessPath;

        if (path is not null && ExtractIconEx(path, 0, out var large, out var small, 1) > 0)
        {
            // 小的那个用不上，取出来就得还回去，不然句柄一直挂着。
            if (small != IntPtr.Zero) DestroyIcon(small);
            if (large != IntPtr.Zero) return (large, true);
        }

        return (LoadIcon(IntPtr.Zero, (IntPtr)IdiApplication), false);
    }

    public void Dispose()
    {
        if (_added)
        {
            Shell_NotifyIcon(NimDelete, ref _data);
            _added = false;
        }

        _source.RemoveHook(OnMessage);
        _source.Dispose();

        // 系统自己的默认图标不能销毁，只有从 exe 抽出来的归我们。
        if (_ownsIcon && _icon != IntPtr.Zero) DestroyIcon(_icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public int dwState;
        public int dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public int uVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, int count);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint pt);
}
