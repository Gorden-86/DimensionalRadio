// 频谱视觉树，照 AF Media Bar 的 SpectrumPresentationPolicy / SpectrumVisualFactory / SpectrumVisualSet
// 合并移植：几何常量和换算策略是一个类，形状工厂和绘制是一个类。
// 视觉树不拥有计时器或采样，只负责把显示值和峰值画到给定的 Canvas 上。
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DimensionalRadio.Plugins.Shared;

/// <summary>频谱显示样式，供桌面频谱与媒体卡片共用。</summary>
internal enum SpectrumStyle
{
    Bars,
    Waveform,
    PixelBars,
    MirroredBars,
    Dots,
    Area
}

/// <summary>频谱几何空间中的一个采样点。</summary>
internal readonly record struct SpectrumPoint(double X, double Y);

/// <summary>当前环境下的透明度、遮罩和峰值帽参数。桌面场景固定用装饰档。</summary>
internal readonly record struct SpectrumVisualTheme(
    bool UseMasks,
    bool ShowPeakMarkers,
    double BarBaseOpacity,
    double DotOpacity,
    double UnlitPixelOpacity)
{
    /// <summary>柱体透明度随电平从基础值升到 1，强信号更实。</summary>
    public double ResolveBarOpacity(float level)
    {
        var normalized = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;
        return BarBaseOpacity + (1 - BarBaseOpacity) * normalized;
    }
}

/// <summary>频谱的几何与样式换算。柱宽柱距固定，高度来自设置，宽度完全由柱数决定。</summary>
internal static class SpectrumGeometry
{
    /// <summary>单根柱子的宽度；桌面看着够粗，圆角后呈胶囊形。</summary>
    public const double BarWidthDip = 5;

    /// <summary>相邻柱子之间的净间距。</summary>
    public const double BarGapDip = 2;

    /// <summary>柱体圆角，半径取半宽就是完整的胶囊。</summary>
    public const double BarCornerRadiusDip = BarWidthDip / 2;

    /// <summary>峰值帽高度。</summary>
    public const double PeakCapHeightDip = 2;

    public const double PeakCapCornerRadiusDip = PeakCapHeightDip / 2;

    /// <summary>光点直径。</summary>
    public const double DotDiameterDip = BarWidthDip;

    /// <summary>峰值点直径。</summary>
    public const double PeakDotDiameterDip = 2;

    /// <summary>柱距：柱宽加净间距。</summary>
    public const double BarPitchDip = BarWidthDip + BarGapDip;

    /// <summary>像素柱单个方块的高度。</summary>
    public const double PixelDotHeightDip = 3;

    /// <summary>像素柱相邻方块之间的净间距。</summary>
    public const double PixelDotGapDip = 2;

    /// <summary>像素柱未点亮方块的不透明度；不画背景分隔块，只显示点亮的方块。</summary>
    public const double UnlitPixelOpacity = 0;

    /// <summary>柱状图的最小柱高；静音时保留这一小段占住槽位。</summary>
    public const double MinimumBarHeightDip = 5;

    /// <summary>波形每两个控制点之间插入的细分段数。</summary>
    public const int WaveformSegmentsPerGap = 6;

    /// <summary>面积曲线每个频段之间只留直线段，峰值不被 Catmull-Rom 抹圆，对齐 audioMotion 的尖锐观感。</summary>
    public const int AreaSegmentsPerGap = 1;

    /// <summary>波形在垂直中线上下各自允许的最大振幅。</summary>
    public static double ResolveWaveformHalfHeightDip(double contentHeightDip) =>
        Math.Max(0, (contentHeightDip - 1) / 2);

    /// <summary>像素柱每列的方块数量。</summary>
    public static int ResolvePixelDotCount(double contentHeightDip) =>
        Math.Max(1, (int)((contentHeightDip + PixelDotGapDip) / (PixelDotHeightDip + PixelDotGapDip)));

    /// <summary>像素柱一列的实际高度。</summary>
    public static double ResolvePixelColumnHeightDip(double contentHeightDip) =>
        ResolvePixelDotCount(contentHeightDip) * (PixelDotHeightDip + PixelDotGapDip) - PixelDotGapDip;

    /// <summary>频谱内容区宽度；柱数为一时没有柱距。</summary>
    public static double CalculateContentWidthDip(int bandCount)
    {
        var count = Math.Max(1, bandCount);
        return count * BarWidthDip + (count - 1) * BarGapDip;
    }

    /// <summary>第 index 根柱子相对内容区左边界的偏移。</summary>
    public static double ResolveBarLeftDip(int index) => Math.Max(0, index) * BarPitchDip;

    /// <summary>
    /// 把归一化音量换算成柱子的纵向缩放。静音时返回最小柱高的比例而不是零，
    /// 暂停时才会留下固定的一小段。
    /// </summary>
    public static double ResolveBarScale(float value, int sensitivityPercent, double contentHeightDip)
    {
        var level = Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f);
        var minHeight = contentHeightDip < 22
            ? Math.Min(MinimumBarHeightDip, Math.Max(2.0, contentHeightDip * 0.16))
            : MinimumBarHeightDip;
        var height = Math.Max(minHeight, contentHeightDip);
        return (minHeight + level * (height - minHeight)) / height;
    }

    /// <summary>把归一化音量换算成像素柱点亮的方块数，至少点亮一个。</summary>
    public static int ResolveLitPixelCount(float value, int sensitivityPercent, double contentHeightDip)
    {
        var level = Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f);
        var dots = ResolvePixelDotCount(contentHeightDip);
        var lit = (int)Math.Round(level * dots, MidpointRounding.AwayFromZero);
        return Math.Clamp(lit, 1, dots);
    }

    /// <summary>像素柱第 dotIndex 个方块（自下而上）相对内容区上边界的偏移。</summary>
    public static double ResolvePixelDotTopDip(int dotIndex, double contentHeightDip)
    {
        var dots = ResolvePixelDotCount(contentHeightDip);
        var columnHeight = ResolvePixelColumnHeightDip(contentHeightDip);
        var index = Math.Clamp(dotIndex, 0, dots - 1);
        var verticalOffset = (contentHeightDip - columnHeight) / 2;
        return verticalOffset + (dots - 1 - index) * (PixelDotHeightDip + PixelDotGapDip);
    }

    /// <summary>波形样式的闭合轮廓：沿上缘向右，再镜像回左，围绕垂直中线对称。</summary>
    public static int WriteWaveformOutline(ReadOnlySpan<float> bands, int sensitivityPercent,
        double contentHeightDip, Span<SpectrumPoint> destination, double? spanWidthDip = null)
    {
        if (bands.Length < 2) return 0;

        var length = 2 * (WaveformSegmentsPerGap * (bands.Length - 1) + 1);
        if (destination.Length < length) throw new ArgumentException("波形轮廓缓冲太小。");

        var count = bands.Length;
        var height = double.IsFinite(contentHeightDip) ? Math.Max(0, contentHeightDip) : 0;
        var maximumHalfHeight = ResolveWaveformHalfHeightDip(height);
        var centre = height / 2;
        var totalWidth = spanWidthDip ?? (count * BarWidthDip + (count - 1) * BarGapDip);
        var step = totalWidth / (count - 1);
        var segments = WaveformSegmentsPerGap * (count - 1);
        WriteTopCurve(bands, sensitivityPercent, centre, maximumHalfHeight, step, WaveformSegmentsPerGap,
            destination[..(segments + 1)]);
        for (var index = 0; index <= segments; index++)
        {
            var point = destination[index];
            destination[length - 1 - index] = new SpectrumPoint(point.X, 2 * centre - point.Y);
        }

        return length;
    }

    /// <summary>面积样式的闭合轮廓：左基线 → 平滑上缘 → 右基线。单柱退化为顶边水平的矩形。</summary>
    public static int WriteAreaOutline(ReadOnlySpan<float> bands, int sensitivityPercent,
        double contentHeightDip, Span<SpectrumPoint> destination, double? spanWidthDip = null)
    {
        if (bands.Length == 0) return 0;

        var length = CalculateAreaPointCount(bands.Length);
        if (destination.Length < length) throw new ArgumentException("面积轮廓缓冲太小。");

        var count = bands.Length;
        var height = double.IsFinite(contentHeightDip) ? Math.Max(0, contentHeightDip) : 0;
        if (count == 1)
        {
            var top = height - ResolveLevel(bands[0], sensitivityPercent) * height;
            var singleWidth = spanWidthDip ?? BarWidthDip;
            destination[0] = new SpectrumPoint(0, height);
            destination[1] = new SpectrumPoint(0, top);
            destination[2] = new SpectrumPoint(singleWidth, top);
            destination[3] = new SpectrumPoint(singleWidth, height);
            return 4;
        }

        var totalWidth = spanWidthDip ?? (count * BarWidthDip + (count - 1) * BarGapDip);
        var step = totalWidth / (count - 1);
        var segments = AreaSegmentsPerGap * (count - 1);
        destination[0] = new SpectrumPoint(0, height);
        WriteTopCurve(bands, sensitivityPercent, height, height, step, AreaSegmentsPerGap,
            destination.Slice(1, segments + 1));
        destination[length - 1] = new SpectrumPoint((count - 1) * step, height);
        return length;
    }

    /// <summary>面积轮廓的点数；单柱为四个角点。</summary>
    public static int CalculateAreaPointCount(int bandCount)
    {
        var count = Math.Max(1, bandCount);
        return count == 1 ? 4 : AreaSegmentsPerGap * (count - 1) + 3;
    }

    /// <summary>频谱样式是否以垂直中线为对称轴。</summary>
    public static bool IsSymmetric(SpectrumStyle style) =>
        style is SpectrumStyle.Waveform or SpectrumStyle.MirroredBars;

    /// <summary>光点中心相对内容区上边界的纵向位置；静音时保留一个离底的槽位。</summary>
    public static double ResolveDotCenterYDip(float value, int sensitivityPercent, double contentHeightDip,
        double dotDiameterDip)
    {
        var level = float.IsFinite(value) ? Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f) : 0f;
        var height = double.IsFinite(contentHeightDip) ? Math.Max(0, contentHeightDip) : 0;
        var radius = dotDiameterDip / 2;
        var usable = Math.Max(0, height - dotDiameterDip);
        return Math.Clamp(radius + (1 - level) * usable, Math.Min(radius, height / 2),
            Math.Max(height / 2, height - radius));
    }

    /// <summary>峰值帽中心相对内容区上边界的纵向位置；对称样式上下各一个。</summary>
    public static double ResolvePeakCapCenterYDip(float value, int sensitivityPercent, double contentHeightDip,
        double capHeightDip, bool symmetric, bool bottom)
    {
        var scale = ResolveBarScale(value, sensitivityPercent, contentHeightDip);
        var center = symmetric
            ? contentHeightDip * (bottom ? 1 + scale : 1 - scale) / 2
            : contentHeightDip * (1 - scale);
        return Math.Clamp(center - capHeightDip / 2, 0, Math.Max(0, contentHeightDip - capHeightDip));
    }

    /// <summary>波形轮廓的点数；长度只由柱数决定，控制端可以一次分配、逐帧原地改写。</summary>
    public static int CalculateWaveformPointCount(int bandCount)
    {
        var count = Math.Max(2, bandCount);
        return 2 * (WaveformSegmentsPerGap * (count - 1) + 1);
    }

    /// <summary>Catmull-Rom 写上缘曲线，控制点取相邻频段的电平。</summary>
    private static void WriteTopCurve(ReadOnlySpan<float> bands, int sensitivityPercent, double baseline,
        double amplitudeRange, double step, int segmentsPerGap, Span<SpectrumPoint> destination)
    {
        var count = bands.Length;
        var segments = segmentsPerGap * (count - 1);
        for (var segment = 0; segment < count - 1; segment++)
        {
            var p0 = ResolveLevel(bands[Math.Max(0, segment - 1)], sensitivityPercent) * amplitudeRange;
            var p1 = ResolveLevel(bands[segment], sensitivityPercent) * amplitudeRange;
            var p2 = ResolveLevel(bands[segment + 1], sensitivityPercent) * amplitudeRange;
            var p3 = ResolveLevel(bands[Math.Min(count - 1, segment + 2)], sensitivityPercent) * amplitudeRange;
            for (var stepIndex = 0; stepIndex < segmentsPerGap; stepIndex++)
            {
                var t = stepIndex / (double)segmentsPerGap;
                var y = 0.5 * ((2 * p1) +
                               (-p0 + p2) * t +
                               (2 * p0 - 5 * p1 + 4 * p2 - p3) * t * t +
                               (-p0 + 3 * p1 - 3 * p2 + p3) * t * t * t);
                var index = segment * segmentsPerGap + stepIndex;
                destination[index] = new SpectrumPoint((segment + t) * step, baseline - Math.Clamp(y, 0, amplitudeRange));
            }
        }

        destination[segments] = new SpectrumPoint(
            (count - 1) * step,
            baseline - ResolveLevel(bands[count - 1], sensitivityPercent) * amplitudeRange);
    }

    private static double ResolveLevel(float value, int sensitivityPercent) =>
        float.IsFinite(value) ? Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f) : 0f;
}

/// <summary>创建无计时器、无订阅的频谱视觉元素。</summary>
internal static class SpectrumVisualFactory
{
    internal static (Border Bar, ScaleTransform Scale) CreateBar(int index, double height, SpectrumStyle style,
        Brush foreground, double initialScale, double widthDip = SpectrumGeometry.BarWidthDip, double? leftDip = null)
    {
        var scale = new ScaleTransform(1, initialScale);
        var bar = new Border
        {
            Background = foreground,
            CornerRadius = new CornerRadius(widthDip / 2),
            Width = widthDip,
            Height = height,
            // 普通柱从底部往上长，对称柱从中线往两边长。
            RenderTransformOrigin = SpectrumGeometry.IsSymmetric(style) ? new Point(.5, .5) : new Point(.5, 1),
            RenderTransform = scale,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(bar, leftDip ?? SpectrumGeometry.ResolveBarLeftDip(index));
        Canvas.SetTop(bar, 0);
        return (bar, scale);
    }

    internal static Border CreatePeakCap(Brush foreground, double widthDip = SpectrumGeometry.BarWidthDip) => new()
    {
        Background = foreground,
        Width = widthDip,
        Height = SpectrumGeometry.PeakCapHeightDip,
        CornerRadius = new CornerRadius(SpectrumGeometry.PeakCapCornerRadiusDip),
        IsHitTestVisible = false,
        Opacity = 0,
        RenderTransform = new TranslateTransform()
    };

    internal static Ellipse CreateDot(double diameter, Brush foreground) => new()
    {
        Width = diameter,
        Height = diameter,
        Fill = foreground,
        IsHitTestVisible = false,
        RenderTransform = new TranslateTransform()
    };

    internal static Border CreatePixel(int index, int dotIndex, double height, Brush foreground,
        double widthDip = SpectrumGeometry.BarWidthDip) => new()
    {
        Background = foreground,
        CornerRadius = new CornerRadius(.5),
        Width = widthDip,
        Height = SpectrumGeometry.PixelDotHeightDip,
        Opacity = SpectrumGeometry.UnlitPixelOpacity,
        IsHitTestVisible = false
    };

    internal static (PathGeometry Geometry, PolyLineSegment Segment) CreateWaveform(ReadOnlySpan<SpectrumPoint> outline)
    {
        var points = new PointCollection(outline.Length);
        foreach (var point in outline) points.Add(new Point(point.X, point.Y));

        var segment = new PolyLineSegment { Points = points };
        var figure = new PathFigure { StartPoint = points[0], IsClosed = true, IsFilled = true };
        figure.Segments.Add(segment);
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return (geometry, segment);
    }

    /// <summary>透明渐变遮罩；只改变同一前景色的 alpha，不引入新颜色。</summary>
    internal static LinearGradientBrush CreateAlphaMask(double topOpacity, double bottomOpacity)
    {
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(Math.Clamp(topOpacity, 0, 1) * 255), 0, 0, 0), 0));
        mask.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(Math.Clamp(bottomOpacity, 0, 1) * 255), 0, 0, 0), 1));
        return mask;
    }

    internal static IEasingFunction CreateEaseOut() => new PowerEase { EasingMode = EasingMode.EaseOut, Power = 3 };
}

/// <summary>
/// 一种频谱样式的视觉树。柱状图走 WPF 合成线程的 ScaleY 动画，其它样式按帧改值；
/// 面积和波形套透明遮罩（顶实底淡），高对比或关掉装饰时移除遮罩恢复实心。
/// </summary>
internal sealed class SpectrumVisualSet
{
    private readonly Canvas _host;
    private readonly SpectrumStyle _style;
    private readonly int _bandCount;
    private readonly double _height;
    private readonly int _sensitivityPercent;
    private readonly bool _showPeakMarkers;
    private readonly double? _spanWidthDip;
    private readonly List<BarVisual> _bars = [];
    private readonly List<PixelVisual> _pixels = [];
    private readonly List<DotVisual> _dots = [];
    private readonly float[] _lastLevels;
    private readonly float[] _lastPeaks;
    private Path? _curve;
    private PolyLineSegment? _curveSegment;
    private SpectrumPoint[] _curveOutline = [];
    private Brush _foreground = Brushes.White;
    private SpectrumVisualTheme _theme;

    internal SpectrumVisualSet(Canvas host, SpectrumStyle style, int bandCount, double height,
        Brush foreground, SpectrumVisualTheme theme, int sensitivityPercent, bool showPeakMarkers,
        double? spanWidthDip = null)
    {
        _host = host;
        _style = style;
        _bandCount = Math.Max(1, bandCount);
        _height = Math.Max(0, height);
        _sensitivityPercent = sensitivityPercent;
        _showPeakMarkers = showPeakMarkers;
        _spanWidthDip = spanWidthDip;
        _theme = theme;
        _lastLevels = new float[_bandCount];
        _lastPeaks = new float[_bandCount];
        Build();
        ApplyForeground(foreground, theme);
    }

    /// <summary>把显示值画到视觉树；柱状图可选择交给合成线程动画。</summary>
    internal void ApplyLevels(ReadOnlySpan<float> levels, bool animate, TimeSpan animationDuration = default)
    {
        Array.Clear(_lastLevels);
        levels[..Math.Min(levels.Length, _bandCount)].CopyTo(_lastLevels);
        switch (_style)
        {
            case SpectrumStyle.Bars:
            case SpectrumStyle.MirroredBars:
                for (var index = 0; index < _bars.Count; index++)
                {
                    var level = ResolveLevel(levels, index);
                    var bar = _bars[index];
                    bar.Apply(SpectrumGeometry.ResolveBarScale(level, _sensitivityPercent, _height),
                        animate, animationDuration);
                    bar.Bar.Opacity = _theme.ResolveBarOpacity(level);
                }

                break;
            case SpectrumStyle.PixelBars:
                for (var index = 0; index < _pixels.Count; index++)
                {
                    var level = ResolveLevel(levels, index);
                    var lit = SpectrumGeometry.ResolveLitPixelCount(level, _sensitivityPercent, _height);
                    var column = _pixels[index];
                    var opacity = _theme.ResolveBarOpacity(level);
                    for (var dotIndex = 0; dotIndex < column.Blocks.Count; dotIndex++)
                        column.Blocks[dotIndex].Opacity = dotIndex < lit ? opacity : _theme.UnlitPixelOpacity;
                }

                break;
            case SpectrumStyle.Waveform:
                ApplyCurve(levels, area: false);
                break;
            case SpectrumStyle.Area:
                ApplyCurve(levels, area: true);
                break;
            case SpectrumStyle.Dots:
                for (var index = 0; index < _dots.Count; index++)
                {
                    var level = ResolveLevel(levels, index);
                    var dot = _dots[index];
                    dot.DotTransform.Y = SpectrumGeometry.ResolveDotCenterYDip(
                        level, _sensitivityPercent, _height, SpectrumGeometry.DotDiameterDip) -
                        SpectrumGeometry.DotDiameterDip / 2;
                    dot.Dot.Opacity = _theme.DotOpacity;
                }

                break;
        }
    }

    /// <summary>把峰值帽或峰值点画到视觉树；设置关掉时整组隐藏。</summary>
    internal void ApplyPeaks(ReadOnlySpan<float> peaks)
    {
        Array.Clear(_lastPeaks);
        peaks[..Math.Min(peaks.Length, _bandCount)].CopyTo(_lastPeaks);
        var show = _theme.ShowPeakMarkers && _showPeakMarkers;
        switch (_style)
        {
            case SpectrumStyle.Bars:
            case SpectrumStyle.MirroredBars:
                for (var index = 0; index < _bars.Count; index++)
                {
                    var peak = ResolveLevel(peaks, index);
                    var bar = _bars[index];
                    var visible = show && peak > SpectrumMotion.FollowerTolerance;
                    ApplyCap(bar.TopCap, bar.TopTransform, visible,
                        SpectrumGeometry.ResolvePeakCapCenterYDip(peak, _sensitivityPercent, _height,
                            SpectrumGeometry.PeakCapHeightDip, bottom: false,
                            symmetric: _style == SpectrumStyle.MirroredBars));
                    ApplyCap(bar.BottomCap, bar.BottomTransform, visible,
                        SpectrumGeometry.ResolvePeakCapCenterYDip(peak, _sensitivityPercent, _height,
                            SpectrumGeometry.PeakCapHeightDip, bottom: true,
                            symmetric: _style == SpectrumStyle.MirroredBars));
                }

                break;
            case SpectrumStyle.PixelBars:
                for (var index = 0; index < _pixels.Count; index++)
                {
                    var peak = ResolveLevel(peaks, index);
                    var column = _pixels[index];
                    var visible = show && peak > SpectrumMotion.FollowerTolerance;
                    column.Peak.Opacity = visible ? 1 : 0;
                    if (visible)
                    {
                        var lit = SpectrumGeometry.ResolveLitPixelCount(peak, _sensitivityPercent, _height);
                        column.PeakTransform.Y = SpectrumGeometry.ResolvePixelDotTopDip(
                            Math.Max(0, lit - 1), _height);
                    }
                }

                break;
            case SpectrumStyle.Dots:
                for (var index = 0; index < _dots.Count; index++)
                {
                    var peak = ResolveLevel(peaks, index);
                    var dot = _dots[index];
                    var visible = show && peak > SpectrumMotion.FollowerTolerance;
                    dot.Peak.Opacity = visible ? 0.65 : 0;
                    if (visible)
                    {
                        dot.PeakTransform.Y = SpectrumGeometry.ResolveDotCenterYDip(
                            peak, _sensitivityPercent, _height, SpectrumGeometry.PeakDotDiameterDip) -
                            SpectrumGeometry.PeakDotDiameterDip / 2;
                    }
                }

                break;
        }
    }

    /// <summary>更新前景与主题；关掉遮罩就恢复实心形状。</summary>
    internal void ApplyForeground(Brush foreground, SpectrumVisualTheme theme)
    {
        _foreground = foreground;
        _theme = theme;
        for (var index = 0; index < _bars.Count; index++)
        {
            var bar = _bars[index];
            bar.Bar.Background = foreground;
            if (bar.TopCap is not null) bar.TopCap.Background = foreground;
            if (bar.BottomCap is not null) bar.BottomCap.Background = foreground;
            bar.Bar.Opacity = theme.ResolveBarOpacity(_lastLevels[index]);
        }

        for (var index = 0; index < _pixels.Count; index++)
        {
            var column = _pixels[index];
            foreach (var block in column.Blocks) block.Background = foreground;

            column.Peak.Background = foreground;
            var level = ResolveLevel(_lastLevels, index);
            var lit = SpectrumGeometry.ResolveLitPixelCount(level, _sensitivityPercent, _height);
            var opacity = theme.ResolveBarOpacity(level);
            for (var dotIndex = 0; dotIndex < column.Blocks.Count; dotIndex++)
                column.Blocks[dotIndex].Opacity = dotIndex < lit ? opacity : theme.UnlitPixelOpacity;
        }

        foreach (var dot in _dots)
        {
            dot.Dot.Fill = foreground;
            dot.Peak.Fill = foreground;
            dot.Dot.Opacity = theme.DotOpacity;
        }

        if (_curve is not null)
        {
            _curve.Fill = foreground;
            _curve.Stroke = foreground;
            _curve.StrokeThickness = _style == SpectrumStyle.Area ? 0.8 : 0.5;
            // 面积与波形统一遵循"幅度越高越不透明"：面积顶缘更实，波形上下缘更实、中线更淡。
            _curve.OpacityMask = theme.UseMasks
                ? _style == SpectrumStyle.Area
                    ? SpectrumVisualFactory.CreateAlphaMask(0.92, 0.25)
                    : CreateRibbonMask()
                : null;
        }

        ApplyPeaks(_lastPeaks);
    }

    /// <summary>把视觉树恢复到静音槽位。</summary>
    internal void Clear()
    {
        Array.Clear(_lastLevels);
        Array.Clear(_lastPeaks);
        ApplyLevels(_lastLevels, animate: false);
        ApplyPeaks(_lastPeaks);
    }

    private void Build()
    {
        switch (_style)
        {
            case SpectrumStyle.Bars:
            case SpectrumStyle.MirroredBars:
                BuildBars();
                break;
            case SpectrumStyle.PixelBars:
                BuildPixels();
                break;
            case SpectrumStyle.Waveform:
            case SpectrumStyle.Area:
                BuildCurve();
                break;
            case SpectrumStyle.Dots:
                BuildDots();
                break;
        }
    }

    private void BuildBars()
    {
        var initialScale = SpectrumGeometry.ResolveBarScale(0, _sensitivityPercent, _height);
        var pitch = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
        var barWidth = _spanWidthDip is not null
            ? Math.Clamp(pitch * 0.48, 2.0, 14.0)
            : SpectrumGeometry.BarWidthDip;

        for (var index = 0; index < _bandCount; index++)
        {
            var left = _spanWidthDip is not null
                ? index * pitch + (pitch - barWidth) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index);
            var (bar, scale) = SpectrumVisualFactory.CreateBar(index, _height, _style, _foreground, initialScale, barWidth, left);
            _host.Children.Add(bar);
            var top = SpectrumVisualFactory.CreatePeakCap(_foreground, barWidth);
            Canvas.SetLeft(top, left);
            _host.Children.Add(top);
            Border? bottom = null;
            if (_style == SpectrumStyle.MirroredBars)
            {
                bottom = SpectrumVisualFactory.CreatePeakCap(_foreground, barWidth);
                Canvas.SetLeft(bottom, left);
                _host.Children.Add(bottom);
            }

            _bars.Add(new BarVisual(bar, scale, top, (TranslateTransform)top.RenderTransform,
                bottom, bottom?.RenderTransform as TranslateTransform));
        }
    }

    private void BuildPixels()
    {
        var dotCount = SpectrumGeometry.ResolvePixelDotCount(_height);
        var pitch = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
        var blockWidth = _spanWidthDip is not null
            ? Math.Clamp(pitch * 0.62, 2.5, 16.0)
            : SpectrumGeometry.BarWidthDip;

        for (var index = 0; index < _bandCount; index++)
        {
            var left = _spanWidthDip is not null
                ? index * pitch + (pitch - blockWidth) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index);
            var blocks = new List<Border>(dotCount);
            for (var dotIndex = 0; dotIndex < dotCount; dotIndex++)
            {
                var block = SpectrumVisualFactory.CreatePixel(index, dotIndex, _height, _foreground, blockWidth);
                _host.Children.Add(block);
                Canvas.SetLeft(block, left);
                Canvas.SetTop(block, SpectrumGeometry.ResolvePixelDotTopDip(dotIndex, _height));
                blocks.Add(block);
            }

            var peak = SpectrumVisualFactory.CreatePeakCap(_foreground, blockWidth);
            Canvas.SetLeft(peak, left);
            _host.Children.Add(peak);
            _pixels.Add(new PixelVisual(blocks, peak, (TranslateTransform)peak.RenderTransform));
        }
    }

    private void BuildDots()
    {
        var pitch = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
        var dotDiameter = _spanWidthDip is not null
            ? Math.Clamp(pitch * 0.36, 3.5, 10.0)
            : SpectrumGeometry.DotDiameterDip;
        for (var index = 0; index < _bandCount; index++)
        {
            var left = _spanWidthDip is not null
                ? index * pitch + (pitch - dotDiameter) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index) +
                  (SpectrumGeometry.BarWidthDip - SpectrumGeometry.DotDiameterDip) / 2;
            var dot = SpectrumVisualFactory.CreateDot(dotDiameter, _foreground);
            Canvas.SetLeft(dot, left);
            Canvas.SetTop(dot, 0);
            _host.Children.Add(dot);
            var peakLeft = _spanWidthDip is not null
                ? index * pitch + (pitch - SpectrumGeometry.PeakDotDiameterDip) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index) +
                  (SpectrumGeometry.BarWidthDip - SpectrumGeometry.PeakDotDiameterDip) / 2;
            var peak = SpectrumVisualFactory.CreateDot(SpectrumGeometry.PeakDotDiameterDip, _foreground);
            Canvas.SetLeft(peak, peakLeft);
            Canvas.SetTop(peak, 0);
            peak.Opacity = 0;
            _host.Children.Add(peak);
            _dots.Add(new DotVisual(dot, (TranslateTransform)dot.RenderTransform,
                peak, (TranslateTransform)peak.RenderTransform));
        }
    }

    private void BuildCurve()
    {
        var zeros = new float[_bandCount];
        var outline = _style == SpectrumStyle.Area
            ? new SpectrumPoint[SpectrumGeometry.CalculateAreaPointCount(_bandCount)]
            : new SpectrumPoint[SpectrumGeometry.CalculateWaveformPointCount(_bandCount)];
        _curveOutline = outline;
        _curve = new Path
        {
            Fill = _foreground,
            Stroke = _foreground,
            StrokeThickness = _style == SpectrumStyle.Area ? 0.8 : 0.5,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _host.Children.Add(_curve);
        var written = _style == SpectrumStyle.Area
            ? SpectrumGeometry.WriteAreaOutline(zeros, _sensitivityPercent, _height, outline, _spanWidthDip)
            : SpectrumGeometry.WriteWaveformOutline(zeros, _sensitivityPercent, _height, outline, _spanWidthDip);
        if (written == 0)
        {
            _curve.Data = null;
            return;
        }

        var (geometry, segment) = SpectrumVisualFactory.CreateWaveform(outline.AsSpan(0, written));
        _curveSegment = segment;
        _curve.Data = geometry;
    }

    private void ApplyCurve(ReadOnlySpan<float> levels, bool area)
    {
        if (_curve is null || _curveSegment is null) return;

        var written = area
            ? SpectrumGeometry.WriteAreaOutline(levels, _sensitivityPercent, _height, _curveOutline, _spanWidthDip)
            : SpectrumGeometry.WriteWaveformOutline(levels, _sensitivityPercent, _height, _curveOutline, _spanWidthDip);
        if (written == 0)
        {
            _curve.Data = null;
            return;
        }

        if (_curveSegment.Points.Count != written)
        {
            var (geometry, segment) = SpectrumVisualFactory.CreateWaveform(_curveOutline.AsSpan(0, written));
            _curveSegment = segment;
            _curve.Data = geometry;
            return;
        }

        for (var index = 0; index < written; index++)
            _curveSegment.Points[index] = new Point(_curveOutline[index].X, _curveOutline[index].Y);
    }

    private LinearGradientBrush CreateRibbonMask()
    {
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(235, 0, 0, 0), 0));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(102, 0, 0, 0), 0.5));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(235, 0, 0, 0), 1));
        return mask;
    }

    private static void ApplyCap(Border? cap, TranslateTransform? transform, bool visible, double top)
    {
        if (cap is null || transform is null) return;

        cap.Opacity = visible ? 1 : 0;
        if (visible) transform.Y = top;
    }

    private static float ResolveLevel(ReadOnlySpan<float> values, int index) =>
        index < values.Length && float.IsFinite(values[index]) ? Math.Clamp(values[index], 0f, 1f) : 0f;

    private sealed class BarVisual(
        Border bar,
        ScaleTransform scale,
        Border topCap,
        TranslateTransform topTransform,
        Border? bottomCap,
        TranslateTransform? bottomTransform)
    {
        private (double Target, bool Animate)? _last;
        internal Border Bar { get; } = bar;
        internal ScaleTransform Scale { get; } = scale;
        internal Border TopCap { get; } = topCap;
        internal TranslateTransform TopTransform { get; } = topTransform;
        internal Border? BottomCap { get; } = bottomCap;
        internal TranslateTransform? BottomTransform { get; } = bottomTransform;

        internal void Apply(double target, bool animate, TimeSpan duration)
        {
            if (_last is { } last && Math.Abs(last.Target - target) < 1e-6 && last.Animate == animate) return;

            _last = (target, animate);
            if (!animate || duration <= TimeSpan.Zero)
            {
                Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                Scale.ScaleY = target;
                return;
            }

            Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation
            {
                To = target,
                Duration = duration,
                EasingFunction = SpectrumVisualFactory.CreateEaseOut()
            }, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private sealed class PixelVisual(List<Border> blocks, Border peak, TranslateTransform peakTransform)
    {
        internal List<Border> Blocks { get; } = blocks;
        internal Border Peak { get; } = peak;
        internal TranslateTransform PeakTransform { get; } = peakTransform;
    }

    private sealed class DotVisual(Ellipse dot, TranslateTransform dotTransform,
        Ellipse peak, TranslateTransform peakTransform)
    {
        internal Ellipse Dot { get; } = dot;
        internal TranslateTransform DotTransform { get; } = dotTransform;
        internal Ellipse Peak { get; } = peak;
        internal TranslateTransform PeakTransform { get; } = peakTransform;
    }
}
