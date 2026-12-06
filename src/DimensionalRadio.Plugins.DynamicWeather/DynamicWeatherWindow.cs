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

namespace DimensionalRadio.Plugins.DynamicWeather;

internal sealed record WeatherWidgetConfig(
    string CityQuery,
    bool Compact,
    string Theme,
    bool AutoInverse,
    bool HideEffectsWhenTransparent,
    bool EnableAnimation,
    bool AudioReactive,
    int RefreshMinutes,
    bool PinToDesktop,
    bool Topmost,
    bool Locked,
    bool ClickThrough);

internal sealed record WeatherWindowMemory(double Left, double Top, bool Manual);

/// <summary>
/// 动态天气桌面挂件窗口：毛玻璃圆角卡片、实时天气粒子、窗口拖拽惯性、昼夜配色自适应与未来预报。
/// </summary>
internal sealed class DynamicWeatherWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x00000010;
    private const double CardWidth = 312;

    private static readonly string MemoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "dynamic-weather.json");

    private readonly IPluginContext _context;
    private readonly Action<string, string> _writeSetting;
    private readonly WeatherService _service = new();
    private readonly DispatcherTimer _refreshTimer = new(DispatcherPriority.Background);

    private readonly Border _card = new();
    private readonly StackPanel _content = new() { Margin = new Thickness(16, 14, 16, 14) };
    private readonly List<Border> _pills = [];
    private readonly DropShadowEffect _cardShadow = new()
    {
        BlurRadius = 18,
        ShadowDepth = 4,
        Opacity = 0.34,
        Color = Colors.Black
    };
    private readonly DropShadowEffect _transparentDarkShadow = new()
    {
        BlurRadius = 7,
        ShadowDepth = 1,
        Opacity = 0.72,
        Color = Colors.Black
    };
    private readonly DropShadowEffect _transparentLightHalo = new()
    {
        BlurRadius = 6,
        ShadowDepth = 0,
        Opacity = 0.92,
        Color = Colors.White
    };
    private readonly AdaptiveToneWatcher _toneWatcher;
    private bool _usesLightText = true;
    private readonly WeatherCanvas _canvas = new();
    private readonly Border _lockBadge = new();
    private readonly TextBlock _lockIcon = new();
    private readonly TextBlock _cityText = new();
    private readonly TextBlock _conditionText = new();
    private readonly Border _aqiBadge = new();
    private readonly TextBlock _aqiText = new();
    private readonly TextBlock _iconGlyph = new();
    private readonly TextBlock _tempText = new();
    private readonly TextBlock _hiLoText = new();
    private readonly TextBlock _feelsText = new();
    private readonly Border _detailSection = new();
    private readonly TextBlock _humidityText = new();
    private readonly TextBlock _windText = new();
    private readonly TextBlock _precipText = new();
    private readonly UniformGrid _forecastGrid = new();
    private readonly TextBlock _statusText = new();

    private WeatherWidgetConfig _config;
    private WeatherSnapshot? _snapshot;
    private (WeatherKind Kind, bool IsDay, string Label)? _previewOverride;
    private readonly float[] _audioBands = new float[8];
    private CancellationTokenSource? _fetchCts;
    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private double _lastDragLeft;
    private double _lastDragTop;
    private bool _manualMoved;
    private bool _lockHovered;
    private Action? _applyDesktopPin;

    public bool Locked => _config.Locked;

    public PanelBounds Bounds => new(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

    public DynamicWeatherWindow(IPluginContext context, Func<WeatherWidgetConfig> readConfig, Action<string, string> writeSetting)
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
        Width = CardWidth + 24;

        BuildVisualTree();
        BuildContextMenu();
        RestorePosition();

        _toneWatcher = new AdaptiveToneWatcher(
            this,
            () => IsVisible && _config.Theme == "透明" && _config.AutoInverse,
            () =>
            {
                var bounds = AdaptiveLyricsTone.PhysicalBounds(_card);
                return bounds.IsEmpty ? [] : [bounds];
            },
            useLightText =>
            {
                _usesLightText = useLightText;
                if (_config.Theme == "透明") RenderSnapshot();
            });

        SourceInitialized += OnSourceInitialized;
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        MouseEnter += (_, _) => UpdateLockVisual();
        MouseLeave += (_, _) =>
        {
            _canvas.SetPointer(null);
            UpdateLockVisual();
        };

        _canvas.ReadAudioEnergy = ReadBassEnergy;
        _refreshTimer.Tick += (_, _) => _ = RefreshWeatherAsync();

        // 启动先读缓存秒显，再后台静默拉取最新天气
        _snapshot = _service.LoadCache();
        ApplyConfig(_config, forceFetch: true);
    }

    public void SetLocked(bool locked)
    {
        if (_config.Locked == locked) return;
        _writeSetting("locked", locked ? "true" : "false");
    }

    public void ApplyConfig(WeatherWidgetConfig config, bool forceFetch = false)
    {
        var cityChanged = !string.Equals(_config.CityQuery, config.CityQuery, StringComparison.OrdinalIgnoreCase);
        _config = config;

        Topmost = !config.PinToDesktop && config.Topmost;
        _applyDesktopPin?.Invoke();
        _detailSection.Visibility = config.Compact ? Visibility.Collapsed : Visibility.Visible;

        _refreshTimer.Stop();
        _refreshTimer.Interval = TimeSpan.FromMinutes(config.RefreshMinutes);
        _refreshTimer.Start();

        var watchTone = config.Theme == "透明" && config.AutoInverse;
        if (!watchTone) _usesLightText = true;
        _toneWatcher.SetEnabled(watchTone);

        RenderSnapshot();
        UpdateLockVisual();

        if (forceFetch || cityChanged || _snapshot is null)
            _ = RefreshWeatherAsync();
    }

    private void BuildVisualTree()
    {
        var outer = new Grid { Margin = new Thickness(12) };

        _card.CornerRadius = new CornerRadius(20);
        _card.BorderThickness = new Thickness(1);
        _card.ClipToBounds = true;
        _card.Effect = _cardShadow;

        var cardGrid = new Grid();
        cardGrid.Children.Add(_canvas);

        var content = _content;

        // 顶栏：城市 + 状态 + AQI 徽章 + 锁定钮
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var locRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _cityText.FontSize = 15;
        _cityText.FontWeight = FontWeights.SemiBold;
        _cityText.Text = "定位中...";
        locRow.Children.Add(_cityText);

        _conditionText.FontSize = 12;
        _conditionText.Margin = new Thickness(8, 2, 0, 0);
        _conditionText.Opacity = 0.84;
        locRow.Children.Add(_conditionText);

        _aqiBadge.CornerRadius = new CornerRadius(8);
        _aqiBadge.Padding = new Thickness(6, 1.5, 6, 1.5);
        _aqiBadge.Margin = new Thickness(8, 0, 0, 0);
        _aqiBadge.VerticalAlignment = VerticalAlignment.Center;
        _aqiBadge.Visibility = Visibility.Collapsed;
        _aqiText.FontSize = 10.5;
        _aqiText.FontWeight = FontWeights.SemiBold;
        _aqiBadge.Child = _aqiText;
        locRow.Children.Add(_aqiBadge);

        header.Children.Add(locRow);

        _lockIcon.FontFamily = new FontFamily("Segoe MDL2 Assets");
        _lockIcon.FontSize = 12;
        _lockIcon.Text = "\uE785";
        _lockIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _lockIcon.VerticalAlignment = VerticalAlignment.Center;

        _lockBadge.Width = 26;
        _lockBadge.Height = 26;
        _lockBadge.CornerRadius = new CornerRadius(13);
        _lockBadge.Cursor = Cursors.Hand;
        _lockBadge.Child = _lockIcon;
        _lockBadge.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            SetLocked(!_config.Locked);
        };
        Grid.SetColumn(_lockBadge, 1);
        header.Children.Add(_lockBadge);

        content.Children.Add(header);

        // 主温度区
        var hero = new Grid { Margin = new Thickness(0, 6, 0, 4) };
        hero.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hero.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftHero = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _iconGlyph.FontFamily = new FontFamily("Segoe UI Emoji");
        _iconGlyph.FontSize = 36;
        _iconGlyph.Margin = new Thickness(0, 0, 10, 0);
        _iconGlyph.VerticalAlignment = VerticalAlignment.Center;
        _iconGlyph.Text = "⛅";
        leftHero.Children.Add(_iconGlyph);

        _tempText.FontSize = 44;
        _tempText.FontWeight = FontWeights.Light;
        _tempText.Text = "--°";
        _tempText.VerticalAlignment = VerticalAlignment.Center;
        leftHero.Children.Add(_tempText);
        hero.Children.Add(leftHero);

        var rightHero = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _hiLoText.FontSize = 12.5;
        _hiLoText.FontWeight = FontWeights.Medium;
        _hiLoText.HorizontalAlignment = HorizontalAlignment.Right;
        rightHero.Children.Add(_hiLoText);

        _feelsText.FontSize = 11.5;
        _feelsText.Opacity = 0.80;
        _feelsText.Margin = new Thickness(0, 3, 0, 0);
        _feelsText.HorizontalAlignment = HorizontalAlignment.Right;
        rightHero.Children.Add(_feelsText);

        Grid.SetColumn(rightHero, 1);
        hero.Children.Add(rightHero);
        content.Children.Add(hero);

        // 完整模式：遥测胶囊 + 未来 4 天预报
        var detailStack = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };

        var pills = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
        var p1 = CreatePill("湿度", _humidityText);
        var p2 = CreatePill("风力", _windText);
        var p3 = CreatePill("降水", _precipText);
        _pills.Add(p1);
        _pills.Add(p2);
        _pills.Add(p3);
        pills.Children.Add(p1);
        pills.Children.Add(p2);
        pills.Children.Add(p3);
        detailStack.Children.Add(pills);

        _forecastGrid.Columns = 4;
        detailStack.Children.Add(_forecastGrid);

        _statusText.FontSize = 10;
        _statusText.Opacity = 0.56;
        _statusText.Margin = new Thickness(0, 8, 0, 0);
        _statusText.HorizontalAlignment = HorizontalAlignment.Right;
        detailStack.Children.Add(_statusText);

        _detailSection.Child = detailStack;
        content.Children.Add(_detailSection);

        cardGrid.Children.Add(content);
        _card.Child = cardGrid;
        outer.Children.Add(_card);
        Content = outer;
    }

    private static Border CreatePill(string label, TextBlock valueBlock)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var title = new TextBlock
        {
            Text = label,
            FontSize = 10,
            Opacity = 0.68,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        valueBlock.FontSize = 11.5;
        valueBlock.FontWeight = FontWeights.SemiBold;
        valueBlock.Margin = new Thickness(0, 2, 0, 0);
        valueBlock.HorizontalAlignment = HorizontalAlignment.Center;
        valueBlock.Text = "--";
        stack.Children.Add(title);
        stack.Children.Add(valueBlock);

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(3, 0, 3, 0),
            Padding = new Thickness(6, 5, 6, 5),
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            Child = stack
        };
    }

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var refresh = new MenuItem { Header = "立即刷新天气" };
        refresh.Click += (_, _) => _ = RefreshWeatherAsync();
        menu.Items.Add(refresh);

        var toggleLayout = new MenuItem { Header = "切换精简 / 完整卡片" };
        toggleLayout.Click += (_, _) => _writeSetting("layout", _config.Compact ? "完整" : "精简");
        menu.Items.Add(toggleLayout);

        var themeMenu = new MenuItem { Header = "卡片配色" };
        foreach (var themeName in new[] { "随天气昼夜", "跟随程序主题", "深色玻璃", "浅色玻璃", "透明" })
        {
            var target = themeName;
            var item = new MenuItem { Header = target };
            item.Click += (_, _) => _writeSetting("theme", target);
            themeMenu.Items.Add(item);
        }
        menu.Items.Add(themeMenu);

        var toggleTransparentFx = new MenuItem { Header = "切换透明下隐藏天气特效" };
        toggleTransparentFx.Click += (_, _) =>
            _writeSetting("hideEffectsWhenTransparent", _config.HideEffectsWhenTransparent ? "false" : "true");
        menu.Items.Add(toggleTransparentFx);

        var previewMenu = new MenuItem { Header = "天气特效试播" };
        AddPreviewItem(previewMenu, "恢复实时天气", null);
        AddPreviewItem(previewMenu, "晴日暖阳", (WeatherKind.Clear, true, "晴日试播"));
        AddPreviewItem(previewMenu, "星夜流星", (WeatherKind.Clear, false, "星夜试播"));
        AddPreviewItem(previewMenu, "雷阵雨", (WeatherKind.Thunderstorm, false, "雷雨试播"));
        AddPreviewItem(previewMenu, "大雪纷飞", (WeatherKind.Snow, true, "雪景试播"));
        menu.Items.Add(previewMenu);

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

    private void AddPreviewItem(MenuItem parent, string title, (WeatherKind Kind, bool IsDay, string Label)? mode)
    {
        var item = new MenuItem { Header = title };
        item.Click += (_, _) =>
        {
            _previewOverride = mode;
            RenderSnapshot();
        };
        parent.Items.Add(item);
    }

    private double ReadBassEnergy()
    {
        if (!_config.AudioReactive) return 0;
        if (!_context.ReadAudioSpectrum(_audioBands)) return 0;
        // 取前 3 个低频段能量作为鼓点驱动
        return (_audioBands[0] * 0.45 + _audioBands[1] * 0.35 + _audioBands[2] * 0.20);
    }

    private async Task RefreshWeatherAsync()
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _fetchCts = cts;

        try
        {
            var data = await _service.FetchAsync(_config.CityQuery, _context.Log, cts.Token);
            if (cts.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                _snapshot = data;
                RenderSnapshot();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _context.Log($"动态天气刷新失败：{ex.Message}");
            await Dispatcher.InvokeAsync(() =>
            {
                if (_snapshot is null)
                {
                    _cityText.Text = _config.CityQuery == "自动" ? "定位失败" : _config.CityQuery;
                    _conditionText.Text = "网络异常";
                }
                _statusText.Text = "刷新失败 · 右键重试";
            });
        }
    }

    private void RenderSnapshot()
    {
        var snap = _snapshot;
        var kind = _previewOverride?.Kind ?? snap?.Kind ?? WeatherKind.PartlyCloudy;
        var isDay = _previewOverride?.IsDay ?? snap?.IsDay ?? (DateTime.Now.Hour is >= 6 and < 19);

        var isTransparent = _config.Theme == "透明";
        var (bgBrush, borderBrush, fgBrush, lightMode) = ResolveTheme(kind, isDay);
        _card.Background = bgBrush;
        _card.BorderBrush = borderBrush;
        _card.Effect = isTransparent ? null : _cardShadow;
        _content.Effect = isTransparent
            ? (lightMode ? _transparentLightHalo : _transparentDarkShadow)
            : null;

        var pillBg = isTransparent
            ? Brushes.Transparent
            : lightMode
                ? new SolidColorBrush(Color.FromArgb(24, 0x16, 0x20, 0x32))
                : new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        foreach (var pill in _pills)
            pill.Background = pillBg;
        Foreground = fgBrush;
        _cityText.Foreground = fgBrush;
        _conditionText.Foreground = fgBrush;
        _tempText.Foreground = fgBrush;
        _hiLoText.Foreground = fgBrush;
        _feelsText.Foreground = fgBrush;
        _humidityText.Foreground = fgBrush;
        _windText.Foreground = fgBrush;
        _precipText.Foreground = fgBrush;
        _statusText.Foreground = fgBrush;
        _lockIcon.Foreground = fgBrush;

        var showFx = _config.EnableAnimation && !(isTransparent && _config.HideEffectsWhenTransparent);
        _canvas.Visibility = showFx ? Visibility.Visible : Visibility.Collapsed;
        _canvas.SetWeather(kind, isDay, showFx, lightMode);

        if (snap is null) return;

        _cityText.Text = snap.CityName;
        _conditionText.Text = _previewOverride?.Label ?? snap.ConditionText;
        _iconGlyph.Text = WeatherEmoji(kind, isDay);
        _tempText.Text = $"{Math.Round(snap.Temperature):0}°";
        _hiLoText.Text = $"最高 {snap.TodayMax}°  最低 {snap.TodayMin}°";
        _feelsText.Text = $"体感 {Math.Round(snap.ApparentTemperature):0}°";
        _humidityText.Text = $"{snap.Humidity}%";
        _windText.Text = $"{snap.WindDirection} {Math.Round(snap.WindSpeedKmh):0}km/h";
        _precipText.Text = $"{snap.PrecipChance}%";
        var tip = BuildQuickTip(snap);
        _statusText.Text = string.IsNullOrEmpty(tip)
            ? $"更新于 {snap.UpdatedAt:HH:mm}"
            : $"{tip}  ·  {snap.UpdatedAt:HH:mm}";

        if (snap.Aqi is { } aqi)
        {
            _aqiBadge.Visibility = Visibility.Visible;
            _aqiBadge.Background = new SolidColorBrush(AqiBadgeColor(aqi));
            _aqiText.Foreground = Brushes.White;
            _aqiText.Text = $"AQI {aqi} {snap.AqiLabel}";
        }
        else
        {
            _aqiBadge.Visibility = Visibility.Collapsed;
        }

        _forecastGrid.Children.Clear();
        foreach (var item in snap.Daily.Take(4))
        {
            var col = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(2, 0, 2, 0)
            };
            col.Children.Add(new TextBlock
            {
                Text = item.DayLabel,
                FontSize = 10.5,
                Opacity = 0.74,
                Foreground = fgBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            col.Children.Add(new TextBlock
            {
                Text = WeatherEmoji(item.Kind, true),
                FontFamily = new FontFamily("Segoe UI Emoji"),
                FontSize = 16,
                Margin = new Thickness(0, 3, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            col.Children.Add(new TextBlock
            {
                Text = $"{item.TempMax}° / {item.TempMin}°",
                FontSize = 10.5,
                FontWeight = FontWeights.Medium,
                Foreground = fgBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            _forecastGrid.Children.Add(col);
        }
    }

    private (Brush Background, Brush Border, Brush Foreground, bool LightMode) ResolveTheme(WeatherKind kind, bool isDay)
    {
        if (_config.Theme == "透明")
        {
            // 纯透明模式：按桌面背景亮度自动反色，保留 1/255 命中底保证未穿透时可拖动
            var darkText = _config.AutoInverse && !_usesLightText;
            var hitBrush = (_config.ClickThrough && _config.Locked)
                ? Brushes.Transparent
                : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            return (
                hitBrush,
                Brushes.Transparent,
                new SolidColorBrush(darkText ? Color.FromRgb(0x0D, 0x0F, 0x14) : Color.FromRgb(0xF8, 0xFA, 0xFF)),
                darkText);
        }

        if (_config.Theme == "跟随程序主题" && _context.GetThemePalette() is { } tp)
        {
            var panel = ParseHexColor(tp.Panel, Color.FromRgb(0x19, 0x1B, 0x23));
            var border = ParseHexColor(tp.Border, Color.FromRgb(0x2D, 0x30, 0x3C));
            var text = ParseHexColor(tp.Text, Color.FromRgb(0xF4, 0xF7, 0xFF));
            return (
                new SolidColorBrush(Color.FromArgb(tp.IsLight ? (byte)0xE8 : (byte)0xE0, panel.R, panel.G, panel.B)),
                new SolidColorBrush(Color.FromArgb(0x70, border.R, border.G, border.B)),
                new SolidColorBrush(text),
                tp.IsLight);
        }

        if (_config.Theme == "深色玻璃")
        {
            return (
                new SolidColorBrush(Color.FromArgb(0xDC, 0x13, 0x18, 0x24)),
                new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
                new SolidColorBrush(Color.FromRgb(0xF4, 0xF7, 0xFF)),
                false);
        }

        if (_config.Theme == "浅色玻璃")
        {
            return (
                new SolidColorBrush(Color.FromArgb(0xE2, 0xF2, 0xF6, 0xFD)),
                new SolidColorBrush(Color.FromArgb(0x40, 0x20, 0x35, 0x55)),
                new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x32)),
                true);
        }

        // 默认「随天气昼夜」：根据天气类型和昼夜生成现代渐变天空卡片
        var (top, bottom) = (kind, isDay) switch
        {
            (WeatherKind.Clear, true) => (Color.FromArgb(0xE6, 0x24, 0x6E, 0xC8), Color.FromArgb(0xE6, 0x45, 0x9C, 0xE6)),
            (WeatherKind.Clear, false) => (Color.FromArgb(0xEB, 0x0E, 0x17, 0x33), Color.FromArgb(0xEB, 0x1D, 0x2C, 0x58)),
            (WeatherKind.PartlyCloudy, true) => (Color.FromArgb(0xE6, 0x2E, 0x64, 0xA6), Color.FromArgb(0xE6, 0x53, 0x84, 0xB8)),
            (WeatherKind.PartlyCloudy, false) => (Color.FromArgb(0xEB, 0x14, 0x1E, 0x38), Color.FromArgb(0xEB, 0x28, 0x37, 0x56)),
            (WeatherKind.Cloudy or WeatherKind.Fog, _) => (Color.FromArgb(0xE6, 0x3A, 0x47, 0x5A), Color.FromArgb(0xE6, 0x52, 0x60, 0x73)),
            (WeatherKind.Thunderstorm, _) => (Color.FromArgb(0xEE, 0x16, 0x1C, 0x2E), Color.FromArgb(0xEE, 0x2A, 0x33, 0x4D)),
            (WeatherKind.LightRain or WeatherKind.HeavyRain or WeatherKind.Sleet, _) => (Color.FromArgb(0xEA, 0x1E, 0x33, 0x52), Color.FromArgb(0xEA, 0x32, 0x4E, 0x70)),
            (WeatherKind.Snow, _) => (Color.FromArgb(0xE6, 0x37, 0x54, 0x7A), Color.FromArgb(0xE6, 0x5A, 0x7B, 0xA3)),
            _ => (Color.FromArgb(0xE6, 0x26, 0x52, 0x8C), Color.FromArgb(0xE6, 0x3D, 0x6F, 0xA8))
        };

        var grad = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0.85, 1));
        return (
            grad,
            new SolidColorBrush(Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF)),
            new SolidColorBrush(Color.FromRgb(0xF7, 0xFA, 0xFF)),
            false);
    }

    private static Color ParseHexColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c)
                return c;
        }
        catch { }
        return fallback;
    }

    private static string WeatherEmoji(WeatherKind kind, bool isDay) => (kind, isDay) switch
    {
        (WeatherKind.Clear, true) => "☀️",
        (WeatherKind.Clear, false) => "🌙",
        (WeatherKind.PartlyCloudy, true) => "⛅",
        (WeatherKind.PartlyCloudy, false) => "☁️",
        (WeatherKind.Cloudy, _) => "☁️",
        (WeatherKind.Fog, _) => "🌫️",
        (WeatherKind.LightRain, _) => "🌦️",
        (WeatherKind.HeavyRain, _) => "🌧️",
        (WeatherKind.Thunderstorm, _) => "⛈️",
        (WeatherKind.Snow, _) => "❄️",
        (WeatherKind.Sleet, _) => "🌨️",
        _ => "⛅"
    };

    private static Color AqiBadgeColor(int aqi) => aqi switch
    {
        <= 50 => Color.FromArgb(0xCC, 0x22, 0xA9, 0x67),
        <= 100 => Color.FromArgb(0xCC, 0xC8, 0x9B, 0x1E),
        <= 150 => Color.FromArgb(0xCC, 0xDF, 0x74, 0x26),
        _ => Color.FromArgb(0xCC, 0xD2, 0x3A, 0x45)
    };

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
            _writeSetting("layout", _config.Compact ? "完整" : "精简");
            return;
        }

        if (_config.Locked) return;

        _dragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _lastDragLeft = Left;
        _lastDragTop = Top;
        CaptureMouse();
    }

    private static string BuildQuickTip(WeatherSnapshot snap)
    {
        if (snap.Kind is WeatherKind.Thunderstorm) return "雷雨天气减少外出";
        if (snap.Kind is WeatherKind.LightRain or WeatherKind.HeavyRain or WeatherKind.Sleet || snap.PrecipChance >= 60)
            return "有降水，出门带伞";
        if (snap.Kind == WeatherKind.Snow) return "降雪路面湿滑注意保暖";
        if (snap.Aqi is > 150) return "空气质量较差建议戴口罩";
        if (snap.ApparentTemperature >= 33) return "气温偏高注意防暑";
        if (snap.ApparentTemperature <= 5) return "气温偏低注意保暖";
        if (snap.WindSpeedKmh >= 30) return "风力较大注意防风";
        return "";
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            _canvas.SetPointer(e.GetPosition(_canvas));
            return;
        }
        var current = PointToScreen(e.GetPosition(this));
        var nextLeft = _dragStartLeft + (current.X - _dragStartScreen.X);
        var nextTop = _dragStartTop + (current.Y - _dragStartScreen.Y);

        // 把窗口位移差喂给天气粒子引擎，产生真实物理惯性
        _canvas.InjectWindowVelocity(nextLeft - _lastDragLeft, nextTop - _lastDragTop);
        _lastDragLeft = nextLeft;
        _lastDragTop = nextTop;

        Left = nextLeft;
        Top = nextTop;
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
                var mem = JsonSerializer.Deserialize<WeatherWindowMemory>(File.ReadAllText(MemoryPath));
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
            // 读位置失败落回默认
        }

        var area = SystemParameters.WorkArea;
        Left = area.Right - (CardWidth + 24) - 24;
        Top = area.Top + 28;
    }

    private void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MemoryPath)!);
            File.WriteAllText(MemoryPath, JsonSerializer.Serialize(new WeatherWindowMemory(Left, Top, _manualMoved)));
        }
        catch
        {
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        _canvas.Stop();
        _toneWatcher.Dispose();
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        SavePosition();
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
