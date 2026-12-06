// 歌词前景自适应：取歌词周围一小片桌面像素，按相对亮度决定用白字还是深色字。
// 阈值和迟滞照 AF Media Bar：背景同时跨亮暗时保持当前色，视频壁纸不会把字色来回翻。
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DimensionalRadio.Plugins.Shared;

/// <summary>一套歌词颜色。深色背景用白字，浅色背景用深字，阴影和卡片跟着翻。</summary>
internal readonly record struct AdaptiveLyricsPalette(Color Text, Color Shadow, Color Card, Color CardBorder)
{
    public static AdaptiveLyricsPalette For(bool usesLightText) => usesLightText
        ? new(Colors.White, Color.FromArgb(0xC0, 0x00, 0x00, 0x00),
            Color.FromArgb(0x52, 0x0A, 0x0A, 0x0C), Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF))
        : new(Color.FromRgb(0x0D, 0x0F, 0x14), Colors.White,
            Color.FromArgb(0xCC, 0xF5, 0xF7, 0xFC), Color.FromArgb(0x33, 0x0D, 0x0F, 0x14));

    /// <summary>拿主字色加透明度，底字、副行这些都用同一支色相。</summary>
    public Color TextWithAlpha(byte alpha) => Color.FromArgb(alpha, Text.R, Text.G, Text.B);
}

/// <summary>
/// 屏幕取色和明暗判定。只读桌面像素，不碰窗口；颜色样本按相对亮度排序后取中位数，
/// 少数亮字、阴影或一张花壁纸拉不偏整块判定。
/// </summary>
internal static class AdaptiveLyricsTone
{
    private const int HorizontalSamples = 9;
    private const int VerticalSamples = 5;
    private const double Hysteresis = 0.025;
    private const double MixedDarkLuminance = 0.08;
    private const double MixedLightLuminance = 0.6;
    private const double MixedMinimumShare = 0.25;

    private static readonly double DarkTextLuminance = RelativeLuminance(Color.FromRgb(0x1C, 0x1C, 0x1C));
    private static readonly double SwitchingLuminance = Math.Sqrt(1.05 * (DarkTextLuminance + 0.05)) - 0.05;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint ScreenCopy = 0x00CC0020 | 0x40000000;

    /// <summary>返回元素在屏幕上的物理像素矩形；还没排版或拿不到屏幕坐标就返回空。</summary>
    public static Int32Rect PhysicalBounds(FrameworkElement element)
    {
        if (element.ActualWidth <= 1 || element.ActualHeight <= 1) return Int32Rect.Empty;

        try
        {
            var origin = element.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(element);

            return new Int32Rect(
                (int)Math.Round(origin.X),
                (int)Math.Round(origin.Y),
                Math.Max(1, (int)Math.Round(element.ActualWidth * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Round(element.ActualHeight * dpi.DpiScaleY)));
        }
        catch (InvalidOperationException)
        {
            return Int32Rect.Empty;
        }
    }

    /// <summary>
    /// 采样几块屏幕区域，判断该用浅字还是深字。上一版结果参与迟滞；采不到就返回 null，让调用方保持原样。
    /// </summary>
    public static bool? Resolve(IReadOnlyList<Int32Rect> regions, bool? previous)
    {
        if (regions.Count == 0) return null;

        var luminances = new List<double>(regions.Count * HorizontalSamples * VerticalSamples);

        foreach (var region in regions)
        {
            Capture(region, luminances);
        }

        if (luminances.Count == 0) return null;

        luminances.Sort();

        // 一块背景里同时有很亮和很暗的部分，按中位数判会来回跳，先保持当前色。
        if (previous is not null)
        {
            var dark = luminances.Count(value => value <= MixedDarkLuminance);
            var light = luminances.Count(value => value >= MixedLightLuminance);

            if (dark >= luminances.Count * MixedMinimumShare && light >= luminances.Count * MixedMinimumShare)
                return previous;
        }

        var median = Percentile(luminances, 0.5);
        var usesLightText = previous ?? median <= SwitchingLuminance;

        if (previous == true && median > SwitchingLuminance + Hysteresis)
            usesLightText = false;
        else if (previous == false && median < SwitchingLuminance - Hysteresis)
            usesLightText = true;

        return usesLightText;
    }

    /// <summary>抓一块屏幕像素，稀疏取 9×5 个点算相对亮度。抓不到就什么都不加。</summary>
    private static void Capture(Int32Rect requested, List<double> luminances)
    {
        var virtualLeft = GetSystemMetrics(SmXVirtualScreen);
        var virtualTop = GetSystemMetrics(SmYVirtualScreen);
        var virtualWidth = GetSystemMetrics(SmCxVirtualScreen);
        var virtualHeight = GetSystemMetrics(SmCyVirtualScreen);

        if (virtualWidth <= 0 || virtualHeight <= 0) return;

        var left = Math.Max(requested.X, virtualLeft);
        var top = Math.Max(requested.Y, virtualTop);
        var right = Math.Min((long)requested.X + requested.Width, (long)virtualLeft + virtualWidth);
        var bottom = Math.Min((long)requested.Y + requested.Height, (long)virtualTop + virtualHeight);

        if (right <= left || bottom <= top) return;

        var width = (int)(right - left);
        var height = (int)(bottom - top);

        // 采样带不该有大块区域，真碰上超大矩形就放弃，别为一次取色开几十 MB。
        if ((long)width * height * 4 > 16L * 1024 * 1024) return;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;

        var memoryDc = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previousBitmap = IntPtr.Zero;

        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero) return;

            var info = new BitmapInfo
            {
                Size = 40,
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32
            };

            bitmap = CreateDIBSection(screenDc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) return;

            previousBitmap = SelectObject(memoryDc, bitmap);
            if (previousBitmap == IntPtr.Zero || previousBitmap == new IntPtr(-1)) return;

            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, left, top, ScreenCopy) || !GdiFlush())
                return;

            for (var row = 0; row < VerticalSamples; row++)
            {
                var y = (int)(((2L * row + 1) * height) / (2L * VerticalSamples));

                for (var column = 0; column < HorizontalSamples; column++)
                {
                    var x = (int)(((2L * column + 1) * width) / (2L * HorizontalSamples));
                    var pixel = Marshal.ReadInt32(bits, (y * width + x) * 4);

                    luminances.Add(RelativeLuminance(Color.FromRgb(
                        (byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel)));
                }
            }
        }
        finally
        {
            if (previousBitmap != IntPtr.Zero && memoryDc != IntPtr.Zero)
                SelectObject(memoryDc, previousBitmap);

            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static double RelativeLuminance(Color color) =>
        0.2126 * ToLinear(color.R) + 0.7152 * ToLinear(color.G) + 0.0722 * ToLinear(color.B);

    private static double ToLinear(byte value)
    {
        var channel = value / 255.0;

        return channel <= 0.04045
            ? channel / 12.92
            : Math.Pow((channel + 0.055) / 1.055, 2.4);
    }

    private static double Percentile(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 1) return sorted[0];

        var position = Math.Clamp(percentile, 0, 1) * (sorted.Count - 1);
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);

        if (lower == upper) return sorted[lower];

        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}

/// <summary>
/// 每隔两秒看一次歌词周围，明暗变了就回调。第一次有结果立即应用；
/// 之后换向要连查两次，免得视频壁纸一帧亮一帧暗就把颜色抽来抽去。
/// </summary>
internal sealed class AdaptiveToneWatcher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConfirmDelay = TimeSpan.FromMilliseconds(180);

    private readonly Window _window;
    private readonly Func<bool> _active;
    private readonly Func<IReadOnlyList<Int32Rect>> _regions;
    private readonly Action<bool> _apply;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _confirm;
    private bool? _tone;
    private bool? _candidate;
    private bool _enabled;
    private bool _disposed;

    public AdaptiveToneWatcher(Window window, Func<bool> active,
        Func<IReadOnlyList<Int32Rect>> regions, Action<bool> apply)
    {
        _window = window;
        _active = active;
        _regions = regions;
        _apply = apply;
        _timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = Interval };
        _confirm = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = ConfirmDelay };

        _timer.Tick += OnTick;
        _confirm.Tick += OnConfirmTick;
        _window.Loaded += OnLoaded;
        _window.Closed += OnClosed;
    }

    /// <summary>用户关掉自动反色就停表，窗口先按默认白字显示；重新打开时丢掉旧判断，立刻重新取一次色。</summary>
    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled)
        {
            if (enabled && !_disposed) _timer.Start();
            return;
        }

        _enabled = enabled;

        if (!enabled)
        {
            _timer.Stop();
            _confirm.Stop();
            _candidate = null;
            _tone = null;
            return;
        }

        _tone = null;
        _candidate = null;

        if (!_disposed)
        {
            _timer.Start();
            Refresh();
        }
    }

    /// <summary>窗口刚展开、拖完位置时手动催一次。</summary>
    public void Refresh()
    {
        if (_disposed || !_enabled || !_window.IsVisible || !_active()) return;

        var proposed = AdaptiveLyricsTone.Resolve(_regions(), _tone);
        if (proposed is null) return;

        if (_tone is null || proposed == _tone)
        {
            _candidate = null;
            if (_tone is not null) return;

            Apply(proposed.Value);
            return;
        }

        if (_candidate == proposed)
        {
            Apply(proposed.Value);
            return;
        }

        _candidate = proposed;
        _confirm.Stop();
        _confirm.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_enabled) _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e) => Refresh();

    private void OnConfirmTick(object? sender, EventArgs e)
    {
        _confirm.Stop();
        Refresh();
    }

    private void Apply(bool tone)
    {
        _tone = tone;
        _candidate = null;
        _confirm.Stop();
        _apply(tone);
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _timer.Stop();
        _confirm.Stop();
        _timer.Tick -= OnTick;
        _confirm.Tick -= OnConfirmTick;
        _window.Loaded -= OnLoaded;
        _window.Closed -= OnClosed;
    }
}
