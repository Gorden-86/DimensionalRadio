using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.SystemMonitor;

internal sealed record MonitorWidgetConfig(
    string Layout,
    string Theme,
    bool HeatColor,
    bool ShowNetwork,
    int IntervalMs,
    bool PinToDesktop,
    bool Topmost,
    bool Locked,
    bool ClickThrough);

internal sealed record MonitorWindowMemory(double Left, double Top, bool Manual);

/// <summary>
/// 现代 CPU / GPU 性能监视桌面挂件窗口：
/// 支持「仪表盘（平滑面积折线图）」「双环极简」「灵动细条」三种现代形态与四套玻璃/霓虹配色。
/// </summary>
internal sealed class SystemMonitorWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;

    private static readonly string MemoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "system-monitor.json");

    private readonly IPluginContext _context;
    private readonly Action<string, string> _writeSetting;
    private readonly HardwareTelemetry _telemetry = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render);
    private readonly float[] _audioBands = new float[8];

    private readonly Border _card = new();
    private readonly Border _lockBadge = new();
    private readonly TextBlock _lockIcon = new();

    // 仪表盘视图控件
    private readonly StackPanel _dashboardView = new();
    private readonly Border _cpuBox = new();
    private readonly Border _gpuBox = new();
    private readonly TextBlock _cpuNameText = new();
    private readonly TextBlock _cpuPctText = new();
    private readonly TextBlock _cpuMetaText = new();
    private readonly SparklineAreaChart _cpuChart = new(60);
    private readonly TextBlock _gpuNameText = new();
    private readonly TextBlock _gpuPctText = new();
    private readonly TextBlock _gpuMetaText = new();
    private readonly SparklineAreaChart _gpuChart = new(60);
    private readonly TextBlock _ramLabelText = new();
    private readonly TextBlock _ramValueText = new();
    private readonly Border _ramBarTrack = new();
    private readonly Border _ramBarFill = new();
    private readonly Grid _netRow = new();
    private readonly TextBlock _netDownText = new();
    private readonly TextBlock _netUpText = new();

    // 双环极简视图控件
    private readonly StackPanel _ringsView = new();
    private readonly RadialGaugeRing _cpuRing = new();
    private readonly RadialGaugeRing _gpuRing = new();
    private readonly TextBlock _ringCpuPct = new();
    private readonly TextBlock _ringGpuPct = new();
    private readonly TextBlock _ringCpuSub = new();
    private readonly TextBlock _ringGpuSub = new();
    private readonly TextBlock _ringFooter = new();

    // 灵动细条视图控件
    private readonly Grid _stripView = new();
    private readonly TextBlock _stripCpuText = new();
    private readonly TextBlock _stripGpuText = new();
    private readonly TextBlock _stripRamText = new();
    private readonly SparklineAreaChart _stripCpuMini = new(24);
    private readonly SparklineAreaChart _stripGpuMini = new(24);

    // 次元终端（原创科幻 HUD 形态）视图控件
    private readonly StackPanel _hudView = new();
    private readonly Border _hudDot = new();
    private readonly TextBlock _hudStatusText = new();
    private readonly TextBlock _hudCpuReadout = new();
    private readonly TextBlock _hudGpuReadout = new();
    private readonly SparklineAreaChart _hudCpuScope = new(60);
    private readonly SparklineAreaChart _hudGpuScope = new(60);
    private readonly TextBlock _hudFooter = new();

    private MonitorWidgetConfig _config;
    private HardwareSnapshot? _lastSnapshot;
    private double _audioPulse;
    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private bool _manualMoved;
    private bool _lockHovered;
    private Action? _applyDesktopPin;

    public bool Locked => _config.Locked;

    public PanelBounds Bounds => new(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

    public SystemMonitorWindow(IPluginContext context, Func<MonitorWidgetConfig> readConfig, Action<string, string> writeSetting)
    {
        _context = context;
        _writeSetting = writeSetting;
        _config = readConfig();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.Height;

        BuildVisualTree();
        BuildContextMenu();
        RestorePosition();

        SourceInitialized += OnSourceInitialized;
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        MouseEnter += (_, _) => UpdateLockVisual();
        MouseLeave += (_, _) => UpdateLockVisual();

        _timer.Tick += (_, _) => SampleAndRender();
        ApplyConfig(_config);
        SampleAndRender();
    }

    public void SetLocked(bool locked)
    {
        if (_config.Locked == locked) return;
        _writeSetting("locked", locked ? "true" : "false");
    }

    public void ApplyConfig(MonitorWidgetConfig config)
    {
        _config = config;
        Topmost = !config.PinToDesktop && config.Topmost;
        _applyDesktopPin?.Invoke();

        Width = config.Layout switch
        {
            "双环极简" => 296,
            "灵动细条" => 392,
            "次元终端" => 356,
            _ => 348
        };

        _dashboardView.Visibility = config.Layout == "仪表盘" ? Visibility.Visible : Visibility.Collapsed;
        _ringsView.Visibility = config.Layout == "双环极简" ? Visibility.Visible : Visibility.Collapsed;
        _stripView.Visibility = config.Layout == "灵动细条" ? Visibility.Visible : Visibility.Collapsed;
        _hudView.Visibility = config.Layout == "次元终端" ? Visibility.Visible : Visibility.Collapsed;
        _netRow.Visibility = config.ShowNetwork ? Visibility.Visible : Visibility.Collapsed;
        _card.CornerRadius = config.Layout switch
        {
            "灵动细条" => new CornerRadius(22),
            "次元终端" => new CornerRadius(12),
            _ => new CornerRadius(20)
        };

        _timer.Stop();
        _timer.Interval = TimeSpan.FromMilliseconds(config.IntervalMs);
        _timer.Start();

        ApplyThemeAndData();
        UpdateLockVisual();
    }

    private void BuildVisualTree()
    {
        var outer = new Grid { Margin = new Thickness(12) };

        _card.BorderThickness = new Thickness(1);
        _card.ClipToBounds = true;
        _card.Effect = new DropShadowEffect
        {
            BlurRadius = 18,
            ShadowDepth = 4,
            Opacity = 0.34,
            Color = Colors.Black
        };

        var cardGrid = new Grid();

        // 1. 仪表盘形态（CPU + GPU 双面积曲线卡 + RAM + 网速）
        _dashboardView.Margin = new Thickness(14, 12, 14, 12);

        BuildMetricCard(_cpuBox, "CPU", _cpuNameText, _cpuPctText, _cpuMetaText, _cpuChart);
        _cpuBox.Margin = new Thickness(0, 0, 0, 8);
        _dashboardView.Children.Add(_cpuBox);

        BuildMetricCard(_gpuBox, "GPU", _gpuNameText, _gpuPctText, _gpuMetaText, _gpuChart);
        _gpuBox.Margin = new Thickness(0, 0, 0, 10);
        _dashboardView.Children.Add(_gpuBox);

        // RAM 进度条行
        var ramHeader = new Grid { Margin = new Thickness(2, 0, 2, 4) };
        ramHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ramHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _ramLabelText.Text = "内存 RAM";
        _ramLabelText.FontSize = 11;
        _ramLabelText.FontWeight = FontWeights.SemiBold;
        _ramLabelText.Opacity = 0.78;
        ramHeader.Children.Add(_ramLabelText);

        _ramValueText.Text = "-- / -- GB";
        _ramValueText.FontSize = 11;
        _ramValueText.FontWeight = FontWeights.Medium;
        Grid.SetColumn(_ramValueText, 1);
        ramHeader.Children.Add(_ramValueText);
        _dashboardView.Children.Add(ramHeader);

        _ramBarTrack.Height = 6;
        _ramBarTrack.CornerRadius = new CornerRadius(3);
        _ramBarTrack.Margin = new Thickness(2, 0, 2, 0);
        _ramBarTrack.ClipToBounds = true;
        _ramBarFill.HorizontalAlignment = HorizontalAlignment.Left;
        _ramBarFill.CornerRadius = new CornerRadius(3);
        _ramBarFill.Width = 0;
        _ramBarTrack.Child = _ramBarFill;
        _dashboardView.Children.Add(_ramBarTrack);

        // 实时网速行
        _netRow.Margin = new Thickness(2, 8, 2, 0);
        _netRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _netRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _netDownText.FontSize = 11;
        _netDownText.Opacity = 0.82;
        _netDownText.Text = "↓ 0 KB/s";
        _netRow.Children.Add(_netDownText);

        _netUpText.FontSize = 11;
        _netUpText.Opacity = 0.82;
        _netUpText.Text = "↑ 0 KB/s";
        Grid.SetColumn(_netUpText, 1);
        _netRow.Children.Add(_netUpText);
        _dashboardView.Children.Add(_netRow);

        cardGrid.Children.Add(_dashboardView);

        // 2. 双环极简形态
        _ringsView.Margin = new Thickness(14, 14, 14, 12);
        var ringCols = new UniformGrid { Columns = 2 };
        ringCols.Children.Add(BuildRingSlot("CPU", _cpuRing, _ringCpuPct, _ringCpuSub));
        ringCols.Children.Add(BuildRingSlot("GPU", _gpuRing, _ringGpuPct, _ringGpuSub));
        _ringsView.Children.Add(ringCols);

        _ringFooter.FontSize = 11;
        _ringFooter.Opacity = 0.78;
        _ringFooter.HorizontalAlignment = HorizontalAlignment.Center;
        _ringFooter.Margin = new Thickness(0, 6, 0, 0);
        _ringFooter.Text = "RAM --%";
        _ringsView.Children.Add(_ringFooter);
        cardGrid.Children.Add(_ringsView);

        // 3. 灵动细条形态
        _stripView.Margin = new Thickness(14, 10, 38, 10);
        _stripView.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stripView.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _stripView.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _stripView.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _stripView.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _stripCpuText.FontSize = 12;
        _stripCpuText.FontWeight = FontWeights.SemiBold;
        _stripCpuText.VerticalAlignment = VerticalAlignment.Center;
        _stripCpuText.Margin = new Thickness(0, 0, 6, 0);
        _stripCpuText.Text = "CPU --%";
        _stripView.Children.Add(_stripCpuText);

        _stripCpuMini.Height = 22;
        _stripCpuMini.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_stripCpuMini, 1);
        _stripView.Children.Add(_stripCpuMini);

        _stripGpuText.FontSize = 12;
        _stripGpuText.FontWeight = FontWeights.SemiBold;
        _stripGpuText.VerticalAlignment = VerticalAlignment.Center;
        _stripGpuText.Margin = new Thickness(0, 0, 6, 0);
        _stripGpuText.Text = "GPU --%";
        Grid.SetColumn(_stripGpuText, 2);
        _stripView.Children.Add(_stripGpuText);

        _stripGpuMini.Height = 22;
        _stripGpuMini.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_stripGpuMini, 3);
        _stripView.Children.Add(_stripGpuMini);

        _stripRamText.FontSize = 11.5;
        _stripRamText.Opacity = 0.85;
        _stripRamText.VerticalAlignment = VerticalAlignment.Center;
        _stripRamText.Text = "RAM --%";
        Grid.SetColumn(_stripRamText, 4);
        _stripView.Children.Add(_stripRamText);

        cardGrid.Children.Add(_stripView);

        // 4. 次元终端（原创科幻 HUD 形态）
        var monoFont = new FontFamily("Cascadia Mono, Consolas, Courier New");
        _hudView.Margin = new Thickness(14, 11, 14, 11);

        var hudTop = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 26, 8)
        };
        _hudDot.Width = 7;
        _hudDot.Height = 7;
        _hudDot.CornerRadius = new CornerRadius(3.5);
        _hudDot.Margin = new Thickness(0, 0, 7, 0);
        hudTop.Children.Add(_hudDot);

        _hudStatusText.FontFamily = monoFont;
        _hudStatusText.FontSize = 10.5;
        _hudStatusText.FontWeight = FontWeights.Bold;
        _hudStatusText.Text = "SYS // NOMINAL";
        hudTop.Children.Add(_hudStatusText);
        _hudView.Children.Add(hudTop);

        _hudCpuReadout.FontFamily = monoFont;
        _hudCpuReadout.FontSize = 11;
        _hudCpuReadout.Margin = new Thickness(0, 0, 0, 3);
        _hudView.Children.Add(_hudCpuReadout);

        _hudCpuScope.Height = 36;
        _hudCpuScope.Margin = new Thickness(0, 0, 0, 8);
        _hudView.Children.Add(_hudCpuScope);

        _hudGpuReadout.FontFamily = monoFont;
        _hudGpuReadout.FontSize = 11;
        _hudGpuReadout.Margin = new Thickness(0, 0, 0, 3);
        _hudView.Children.Add(_hudGpuReadout);

        _hudGpuScope.Height = 36;
        _hudGpuScope.Margin = new Thickness(0, 0, 0, 8);
        _hudView.Children.Add(_hudGpuScope);

        _hudFooter.FontFamily = monoFont;
        _hudFooter.FontSize = 10;
        _hudFooter.Opacity = 0.78;
        _hudView.Children.Add(_hudFooter);

        cardGrid.Children.Add(_hudView);

        // 右上角悬浮锁定钮
        _lockIcon.FontFamily = new FontFamily("Segoe MDL2 Assets");
        _lockIcon.FontSize = 11.5;
        _lockIcon.Text = "\uE785";
        _lockIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _lockIcon.VerticalAlignment = VerticalAlignment.Center;

        _lockBadge.Width = 24;
        _lockBadge.Height = 24;
        _lockBadge.CornerRadius = new CornerRadius(12);
        _lockBadge.Cursor = Cursors.Hand;
        _lockBadge.HorizontalAlignment = HorizontalAlignment.Right;
        _lockBadge.VerticalAlignment = VerticalAlignment.Top;
        _lockBadge.Margin = new Thickness(0, 8, 8, 0);
        _lockBadge.Child = _lockIcon;
        _lockBadge.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            SetLocked(!_config.Locked);
        };
        cardGrid.Children.Add(_lockBadge);

        _card.Child = cardGrid;
        outer.Children.Add(_card);
        Content = outer;
    }

    private static void BuildMetricCard(
        Border container, string badgeTitle, TextBlock nameText, TextBlock pctText, TextBlock metaText, SparklineAreaChart chart)
    {
        container.CornerRadius = new CornerRadius(14);
        container.Padding = new Thickness(12, 9, 12, 8);
        container.BorderThickness = new Thickness(1);

        var stack = new StackPanel();

        var top = new Grid { Margin = new Thickness(0, 0, 20, 4) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = badgeTitle,
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Opacity = 0.72,
            Margin = new Thickness(0, 0, 6, 0)
        });
        nameText.FontSize = 11;
        nameText.Opacity = 0.62;
        nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        nameText.MaxWidth = 155;
        titleRow.Children.Add(nameText);
        left.Children.Add(titleRow);

        metaText.FontSize = 10.5;
        metaText.Opacity = 0.76;
        metaText.Margin = new Thickness(0, 2, 0, 0);
        left.Children.Add(metaText);
        top.Children.Add(left);

        pctText.FontSize = 24;
        pctText.FontWeight = FontWeights.SemiBold;
        pctText.VerticalAlignment = VerticalAlignment.Center;
        pctText.Text = "0%";
        Grid.SetColumn(pctText, 1);
        top.Children.Add(pctText);

        stack.Children.Add(top);

        chart.Height = 46;
        stack.Children.Add(chart);

        container.Child = stack;
    }

    private static Grid BuildRingSlot(string label, RadialGaugeRing ring, TextBlock pctText, TextBlock subText)
    {
        var grid = new Grid { Margin = new Thickness(4, 0, 4, 0) };
        ring.Width = 108;
        ring.Height = 108;
        grid.Children.Add(ring);

        var center = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        center.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        pctText.FontSize = 22;
        pctText.FontWeight = FontWeights.SemiBold;
        pctText.HorizontalAlignment = HorizontalAlignment.Center;
        pctText.Text = "0%";
        center.Children.Add(pctText);

        subText.FontSize = 10;
        subText.Opacity = 0.75;
        subText.HorizontalAlignment = HorizontalAlignment.Center;
        subText.Margin = new Thickness(0, 1, 0, 0);
        center.Children.Add(subText);

        grid.Children.Add(center);
        return grid;
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var switchLayout = new MenuItem { Header = "切换布局（仪表盘 / 双环 / 细条 / 次元终端）" };
        switchLayout.Click += (_, _) => CycleLayout();
        menu.Items.Add(switchLayout);

        var toggleLock = new MenuItem { Header = "锁定 / 解锁位置" };
        toggleLock.Click += (_, _) => SetLocked(!_config.Locked);
        menu.Items.Add(toggleLock);

        var togglePin = new MenuItem { Header = "切换固定于桌面" };
        togglePin.Click += (_, _) => _writeSetting("pinToDesktop", _config.PinToDesktop ? "false" : "true");
        menu.Items.Add(togglePin);

        var toggleTopmost = new MenuItem { Header = "切换窗口置顶" };
        toggleTopmost.Click += (_, _) =>
        {
            if (_config.PinToDesktop) _writeSetting("pinToDesktop", "false");
            _writeSetting("topmost", _config.Topmost ? "false" : "true");
        };
        menu.Items.Add(toggleTopmost);

        ContextMenu = menu;
    }

    private void CycleLayout()
    {
        var next = _config.Layout switch
        {
            "仪表盘" => "双环极简",
            "双环极简" => "灵动细条",
            "灵动细条" => "次元终端",
            _ => "仪表盘"
        };
        _writeSetting("layout", next);
    }

    private void SampleAndRender()
    {
        _lastSnapshot = _telemetry.Sample();
        _audioPulse = _context.ReadAudioSpectrum(_audioBands)
            ? (_audioBands[0] * 0.5 + _audioBands[1] * 0.3 + _audioBands[2] * 0.2)
            : 0;

        _cpuChart.Push(_lastSnapshot.CpuPercent);
        _gpuChart.Push(_lastSnapshot.GpuPercent);
        _stripCpuMini.Push(_lastSnapshot.CpuPercent);
        _stripGpuMini.Push(_lastSnapshot.GpuPercent);
        _hudCpuScope.Push(_lastSnapshot.CpuPercent);
        _hudGpuScope.Push(_lastSnapshot.GpuPercent);
        ApplyThemeAndData();
    }

    private void ApplyThemeAndData()
    {
        var (cardBg, cardBorder, boxBg, boxBorder, fgBrush, baseCpuColor, baseGpuColor, lightMode) = ResolveTheme();

        _card.Background = cardBg;
        _card.BorderBrush = cardBorder;
        _cpuBox.Background = boxBg;
        _cpuBox.BorderBrush = boxBorder;
        _gpuBox.Background = boxBg;
        _gpuBox.BorderBrush = boxBorder;
        Foreground = fgBrush;
        _lockIcon.Foreground = fgBrush;
        _ramBarTrack.Background = new SolidColorBrush(lightMode
            ? Color.FromArgb(26, 0x1E, 0x29, 0x3B)
            : Color.FromArgb(28, 0xFF, 0xFF, 0xFF));

        var s = _lastSnapshot;
        if (s is null) return;

        var cpuColor = ApplyHeatColor(baseCpuColor, s.CpuPercent);
        var gpuColor = ApplyHeatColor(baseGpuColor, s.GpuPercent);
        var ramColor = ApplyHeatColor(Color.FromRgb(0xA7, 0x8B, 0xFA), s.RamPercent);

        _cpuChart.Configure(cpuColor, showGrid: true, lightMode, showPeakLine: true, pulseBoost: _audioPulse);
        _gpuChart.Configure(gpuColor, showGrid: true, lightMode, showPeakLine: true, pulseBoost: _audioPulse);
        _stripCpuMini.Configure(cpuColor, showGrid: false, lightMode, showPeakLine: false, pulseBoost: _audioPulse);
        _stripGpuMini.Configure(gpuColor, showGrid: false, lightMode, showPeakLine: false, pulseBoost: _audioPulse);
        _hudCpuScope.Configure(cpuColor, showGrid: true, lightMode, showPeakLine: true, pulseBoost: _audioPulse);
        _hudGpuScope.Configure(gpuColor, showGrid: true, lightMode, showPeakLine: true, pulseBoost: _audioPulse);

        // 仪表盘数值
        _cpuNameText.Text = s.CpuName;
        _cpuPctText.Text = $"{Math.Round(s.CpuPercent):0}%";
        _cpuPctText.Foreground = new SolidColorBrush(cpuColor);
        var cpuPeak = Math.Round(_cpuChart.PeakValue);
        _cpuMetaText.Text = s.CpuClockGHz is { } ghz
            ? $"{ghz:F2} GHz · PEAK {cpuPeak:0}%"
            : $"{Environment.ProcessorCount} 线程 · PEAK {cpuPeak:0}%";

        _gpuNameText.Text = s.GpuName;
        _gpuPctText.Text = $"{Math.Round(s.GpuPercent):0}%";
        _gpuPctText.Foreground = new SolidColorBrush(gpuColor);

        var gpuPeak = Math.Round(_gpuChart.PeakValue);
        var gpuMetaParts = new List<string>(4);
        if (s.GpuTempC is { } t) gpuMetaParts.Add($"{Math.Round(t):0}°C");
        if (s.GpuMemUsedGb is { } mu && s.GpuMemTotalGb is { } mt) gpuMetaParts.Add($"{mu:F1}/{mt:F0}G");
        if (s.GpuPowerW is { } pw) gpuMetaParts.Add($"{Math.Round(pw):0}W");
        gpuMetaParts.Add($"PEAK {gpuPeak:0}%");
        _gpuMetaText.Text = string.Join(" · ", gpuMetaParts);

        _ramValueText.Text = $"{s.RamUsedGb:F1} / {s.RamTotalGb:F0} GB ({Math.Round(s.RamPercent):0}%)";
        _ramBarFill.Background = new SolidColorBrush(ramColor);
        var trackWidth = Math.Max(0, _ramBarTrack.ActualWidth > 0 ? _ramBarTrack.ActualWidth : 292);
        _ramBarFill.Width = trackWidth * (s.RamPercent / 100.0);

        _netDownText.Text = $"↓ {FormatSpeed(s.NetDownBps)}";
        _netUpText.Text = $"↑ {FormatSpeed(s.NetUpBps)}";

        // 双环极简数值
        _cpuRing.Update(s.CpuPercent, cpuColor, lightMode);
        _gpuRing.Update(s.GpuPercent, gpuColor, lightMode);
        _ringCpuPct.Text = $"{Math.Round(s.CpuPercent):0}%";
        _ringGpuPct.Text = $"{Math.Round(s.GpuPercent):0}%";
        _ringCpuSub.Text = s.CpuClockGHz is { } g ? $"{g:F1} GHz" : "负载";
        _ringGpuSub.Text = s.GpuTempC is { } gt ? $"{Math.Round(gt):0}°C" : "负载";
        _ringFooter.Text = $"RAM {s.RamUsedGb:F1}/{s.RamTotalGb:F0}GB ({Math.Round(s.RamPercent):0}%)"
                           + (s.GpuPowerW is { } w ? $"  ·  GPU {Math.Round(w):0}W" : "");

        // 灵动细条数值
        _stripCpuText.Text = $"CPU {Math.Round(s.CpuPercent):0}%";
        _stripCpuText.Foreground = new SolidColorBrush(cpuColor);
        _stripGpuText.Text = s.GpuTempC is { } st
            ? $"GPU {Math.Round(s.GpuPercent):0}% {Math.Round(st):0}°"
            : $"GPU {Math.Round(s.GpuPercent):0}%";
        _stripGpuText.Foreground = new SolidColorBrush(gpuColor);
        _stripRamText.Text = $"RAM {Math.Round(s.RamPercent):0}%";

        // 次元终端 HUD 数值
        var maxLoad = Math.Max(s.CpuPercent, s.GpuPercent);
        var (statusLabel, dotColor) = maxLoad >= 85
            ? ("SYS // OVERLOAD", Color.FromRgb(0xF8, 0x71, 0x71))
            : maxLoad >= 60
                ? ("SYS // BOOST", Color.FromRgb(0xFB, 0xBF, 0x24))
                : ("SYS // NOMINAL", Color.FromRgb(0x34, 0xD3, 0x99));
        _hudDot.Background = new SolidColorBrush(dotColor);
        _hudStatusText.Text = _audioPulse > 0.15 ? $"{statusLabel} · SYNC" : statusLabel;
        _hudStatusText.Foreground = new SolidColorBrush(dotColor);

        _hudCpuReadout.Text = $"CPU {Math.Round(s.CpuPercent),3:0}%  PEAK {cpuPeak,3:0}%"
                              + (s.CpuClockGHz is { } hg ? $"  {hg:F2}GHz" : "");
        _hudCpuReadout.Foreground = new SolidColorBrush(cpuColor);

        var gpuTempPart = s.GpuTempC is { } hgt ? $"  {Math.Round(hgt):0}°C" : "";
        var gpuPwrPart = s.GpuPowerW is { } hgw ? $"  {Math.Round(hgw):0}W" : "";
        _hudGpuReadout.Text = $"GPU {Math.Round(s.GpuPercent),3:0}%  PEAK {gpuPeak,3:0}%{gpuTempPart}{gpuPwrPart}";
        _hudGpuReadout.Foreground = new SolidColorBrush(gpuColor);

        var hudNet = _config.ShowNetwork ? $"  ↓{FormatSpeed(s.NetDownBps)} ↑{FormatSpeed(s.NetUpBps)}" : "";
        _hudFooter.Text = $"RAM {s.RamUsedGb:F1}/{s.RamTotalGb:F0}G ({Math.Round(s.RamPercent):0}%){hudNet}";
    }

    private Color ApplyHeatColor(Color baseColor, double percent)
    {
        if (!_config.HeatColor) return baseColor;
        if (percent >= 85) return Color.FromRgb(0xF8, 0x71, 0x71); // 珊瑚红告警
        if (percent >= 65) return Color.FromRgb(0xFB, 0xBF, 0x24); // 暖琥珀提示
        return baseColor;
    }

    private (Brush CardBg, Brush CardBorder, Brush BoxBg, Brush BoxBorder, Brush Fg, Color Cpu, Color Gpu, bool LightMode) ResolveTheme()
    {
        return _config.Theme switch
        {
            "透明" => (
                Brushes.Transparent,
                Brushes.Transparent,
                new SolidColorBrush(Color.FromArgb(0x36, 0x0B, 0x10, 0x1C)),
                new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                new SolidColorBrush(Color.FromRgb(0xF5, 0xF8, 0xFF)),
                Color.FromRgb(0x38, 0xBD, 0xF8),
                Color.FromRgb(0x34, 0xD3, 0x99),
                false),
            "浅色玻璃" => (
                new SolidColorBrush(Color.FromArgb(0xE6, 0xF3, 0xF6, 0xFC)),
                new SolidColorBrush(Color.FromArgb(0x38, 0x1E, 0x29, 0x3B)),
                new SolidColorBrush(Color.FromArgb(0xB5, 0xFF, 0xFF, 0xFF)),
                new SolidColorBrush(Color.FromArgb(0x22, 0x1E, 0x29, 0x3B)),
                new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x32)),
                Color.FromRgb(0x02, 0x84, 0xC7),
                Color.FromRgb(0x05, 0x96, 0x69),
                true),
            "跟随程序主题" => ResolveAppTheme(),
            "跟随封面" => ResolveCoverTheme(),
            "极夜霓虹" => (
                new LinearGradientBrush(
                    Color.FromArgb(0xEC, 0x0B, 0x0D, 0x1A),
                    Color.FromArgb(0xEC, 0x16, 0x12, 0x2B),
                    new Point(0, 0), new Point(1, 1)),
                new SolidColorBrush(Color.FromArgb(0x45, 0x8B, 0x5C, 0xF6)),
                new SolidColorBrush(Color.FromArgb(0x55, 0x1B, 0x1E, 0x36)),
                new SolidColorBrush(Color.FromArgb(0x28, 0xC4, 0xB5, 0xFD)),
                new SolidColorBrush(Color.FromRgb(0xF5, 0xF3, 0xFF)),
                Color.FromRgb(0x22, 0xD3, 0xEE),
                Color.FromRgb(0xE8, 0x79, 0xF9),
                false),
            _ => ( // 深色玻璃
                new SolidColorBrush(Color.FromArgb(0xE0, 0x11, 0x16, 0x22)),
                new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
                new SolidColorBrush(Color.FromArgb(0x52, 0x1E, 0x27, 0x38)),
                new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)),
                new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
                Color.FromRgb(0x38, 0xBD, 0xF8),
                Color.FromRgb(0x34, 0xD3, 0x99),
                false)
        };
    }

    private (Brush CardBg, Brush CardBorder, Brush BoxBg, Brush BoxBorder, Brush Fg, Color Cpu, Color Gpu, bool LightMode) ResolveAppTheme()
    {
        var tp = _context.GetThemePalette();
        if (tp is null) return ResolveCoverTheme();

        var panel = ParseHexColor(tp.Panel, Color.FromRgb(0x19, 0x1B, 0x23));
        var panelAlt = ParseHexColor(tp.PanelAlt, Color.FromRgb(0x22, 0x25, 0x30));
        var border = ParseHexColor(tp.Border, Color.FromRgb(0x2D, 0x30, 0x3C));
        var text = ParseHexColor(tp.Text, Color.FromRgb(0xF1, 0xF5, 0xF9));
        var primary = ParseHexColor(tp.Accent, Color.FromRgb(0x38, 0xBD, 0xF8));
        var secondary = Color.FromRgb(
            (byte)Math.Clamp(primary.G * 0.65 + primary.B * 0.35 + 42, 60, 240),
            (byte)Math.Clamp(primary.B * 0.55 + primary.R * 0.45 + 36, 70, 240),
            (byte)Math.Clamp(primary.R * 0.60 + primary.G * 0.40 + 48, 70, 245));

        return (
            new SolidColorBrush(Color.FromArgb(tp.IsLight ? (byte)0xEB : (byte)0xE4, panel.R, panel.G, panel.B)),
            new SolidColorBrush(Color.FromArgb(0x78, border.R, border.G, border.B)),
            new SolidColorBrush(Color.FromArgb(tp.IsLight ? (byte)0xB5 : (byte)0x88, panelAlt.R, panelAlt.G, panelAlt.B)),
            new SolidColorBrush(Color.FromArgb(0x45, border.R, border.G, border.B)),
            new SolidColorBrush(text),
            primary,
            secondary,
            tp.IsLight);
    }

    private (Brush CardBg, Brush CardBorder, Brush BoxBg, Brush BoxBorder, Brush Fg, Color Cpu, Color Gpu, bool LightMode) ResolveCoverTheme()
    {
        var hex = _context.GetCoverAccent();
        if (string.IsNullOrWhiteSpace(hex)) hex = _context.GetThemeAccent();
        var primary = ParseHexColor(hex, Color.FromRgb(0x38, 0xBD, 0xF8));
        // 从封面主色平滑派生第二通道色（轻度色相错位，保证 CPU/GPU 曲线区分度）
        var secondary = Color.FromRgb(
            (byte)Math.Clamp((primary.G * 0.65 + primary.B * 0.35 + 42), 60, 245),
            (byte)Math.Clamp((primary.B * 0.55 + primary.R * 0.45 + 36), 80, 245),
            (byte)Math.Clamp((primary.R * 0.60 + primary.G * 0.40 + 48), 80, 250));

        var bgTop = Color.FromArgb(0xE6, (byte)(primary.R * 0.14 + 10), (byte)(primary.G * 0.14 + 12), (byte)(primary.B * 0.14 + 18));
        var bgBot = Color.FromArgb(0xEC, (byte)(secondary.R * 0.12 + 8), (byte)(secondary.G * 0.12 + 10), (byte)(secondary.B * 0.12 + 16));

        return (
            new LinearGradientBrush(bgTop, bgBot, new Point(0, 0), new Point(1, 1)),
            new SolidColorBrush(Color.FromArgb(0x52, primary.R, primary.G, primary.B)),
            new SolidColorBrush(Color.FromArgb(0x46, (byte)(primary.R * 0.22 + 16), (byte)(primary.G * 0.22 + 18), (byte)(primary.B * 0.22 + 26))),
            new SolidColorBrush(Color.FromArgb(0x2A, primary.R, primary.G, primary.B)),
            new SolidColorBrush(Color.FromRgb(0xF5, 0xF8, 0xFF)),
            primary,
            secondary,
            false);
    }

    private static Color ParseHexColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c)
                return c;
        }
        catch
        {
        }
        return fallback;
    }

    private static string FormatSpeed(double bps)
    {
        if (bps >= 1024 * 1024) return $"{bps / (1024 * 1024):F1} MB/s";
        if (bps >= 1024) return $"{bps / 1024:F0} KB/s";
        return $"{bps:F0} B/s";
    }

    private void UpdateLockVisual()
    {
        _lockIcon.Text = _config.Locked ? "\uE72E" : "\uE785";
        var show = IsMouseOver || _lockHovered || _config.Locked;
        _lockBadge.Opacity = show ? (_config.Locked ? 0.85 : 0.72) : 0.0;
        _lockBadge.Background = new SolidColorBrush(Color.FromArgb(show ? (byte)0x38 : (byte)0x00, 0, 0, 0));
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        SetWindowLong(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
        _applyDesktopPin = PanelDesktopPin.Attach(this, () => _config.PinToDesktop);

        PanelClickThrough.Attach(
            this,
            IsOverLockButton,
            () => _config.ClickThrough && _config.Locked && _config.Theme == "透明",
            hover =>
            {
                if (_lockHovered == hover) return;
                _lockHovered = hover;
                UpdateLockVisual();
            });
    }

    private bool IsOverLockButton(Point windowPoint)
    {
        if (!_lockBadge.IsVisible) return false;
        var pt = _lockBadge.TranslatePoint(new Point(0, 0), this);
        var rect = new Rect(pt, new Size(_lockBadge.ActualWidth, _lockBadge.ActualHeight));
        rect.Inflate(4, 4);
        return rect.Contains(windowPoint);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            CycleLayout();
            return;
        }

        if (_config.Locked) return;

        _dragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var current = PointToScreen(e.GetPosition(this));
        Left = _dragStartLeft + (current.X - _dragStartScreen.X);
        Top = _dragStartTop + (current.Y - _dragStartScreen.Y);
        _manualMoved = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        SavePosition();
    }

    private void RestorePosition()
    {
        try
        {
            if (File.Exists(MemoryPath))
            {
                var mem = JsonSerializer.Deserialize<MonitorWindowMemory>(File.ReadAllText(MemoryPath));
                if (mem is not null && mem.Manual)
                {
                    Left = mem.Left;
                    Top = mem.Top;
                    _manualMoved = true;
                    return;
                }
            }
        }
        catch
        {
        }

        var area = SystemParameters.WorkArea;
        Left = area.Right - 360 - 24;
        Top = area.Top + 310;
    }

    private void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(new MonitorWindowMemory(Left, Top, _manualMoved)));
        }
        catch
        {
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _telemetry.Dispose();
        SavePosition();
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
