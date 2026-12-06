using System.Windows;
using System.Windows.Media;

namespace DimensionalRadio.Plugins.SystemMonitor;

/// <summary>
/// 现代平滑面积折线图（Sparkline Area Chart）：
/// 支持 60 点滚动历史、柔和刻度虚线、垂直渐变面积填充、平滑贝塞尔曲线和末端高亮光点。
/// </summary>
internal sealed class SparklineAreaChart : FrameworkElement
{
    private readonly double[] _samples;
    private int _count;
    private int _head;
    private Color _accent = Color.FromRgb(0x38, 0xBD, 0xF8);
    private bool _showGrid = true;
    private bool _showPeakLine = true;
    private bool _lightMode;
    private double _pulseBoost;

    /// <summary>当前窗口内的历史峰值（0–100）。</summary>
    public double PeakValue { get; private set; }

    public SparklineAreaChart(int capacity = 60)
    {
        _samples = new double[Math.Max(10, capacity)];
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    public void Configure(Color accent, bool showGrid, bool lightMode, bool showPeakLine = true, double pulseBoost = 0)
    {
        _accent = accent;
        _showGrid = showGrid;
        _showPeakLine = showPeakLine;
        _lightMode = lightMode;
        _pulseBoost = Math.Clamp(pulseBoost, 0, 1);
        InvalidateVisual();
    }

    public void Push(double value)
    {
        _samples[_head] = Math.Clamp(value, 0, 100);
        _head = (_head + 1) % _samples.Length;
        if (_count < _samples.Length) _count++;

        double peak = 0;
        for (var i = 0; i < _count; i++)
        {
            if (_samples[i] > peak) peak = _samples[i];
        }
        PeakValue = peak;

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        // 柔和水平参考虚线
        if (_showGrid)
        {
            var gridColor = _lightMode
                ? Color.FromArgb(24, 0x1E, 0x29, 0x3B)
                : Color.FromArgb(24, 0xFF, 0xFF, 0xFF);
            var gridPen = new Pen(new SolidColorBrush(gridColor), 0.8)
            {
                DashStyle = new DashStyle([3, 4], 0)
            };
            dc.DrawLine(gridPen, new Point(0, h * 0.25), new Point(w, h * 0.25));
            dc.DrawLine(gridPen, new Point(0, h * 0.50), new Point(w, h * 0.50));
            dc.DrawLine(gridPen, new Point(0, h * 0.75), new Point(w, h * 0.75));
        }

        if (_count < 2) return;

        var cap = _samples.Length;
        var startIdx = (_head - _count + cap) % cap;
        var stepX = w / (cap - 1);
        var offsetX = (cap - _count) * stepX;

        var points = new Point[_count];
        for (var i = 0; i < _count; i++)
        {
            var v = _samples[(startIdx + i) % cap];
            var x = offsetX + i * stepX;
            var y = h - 2 - (v / 100.0) * (h - 6);
            points[i] = new Point(x, y);
        }

        var lineGeo = BuildSmoothGeometry(points, closedArea: false, h);
        var areaGeo = BuildSmoothGeometry(points, closedArea: true, h);

        // 垂直渐变面积填充
        var fillBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        fillBrush.GradientStops.Add(new GradientStop(Color.FromArgb(92, _accent.R, _accent.G, _accent.B), 0.0));
        fillBrush.GradientStops.Add(new GradientStop(Color.FromArgb(28, _accent.R, _accent.G, _accent.B), 0.65));
        fillBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, _accent.R, _accent.G, _accent.B), 1.0));
        dc.DrawGeometry(fillBrush, null, areaGeo);

        // 柔和外发光描边 + 主曲线
        var glowPen = new Pen(new SolidColorBrush(Color.FromArgb(55, _accent.R, _accent.G, _accent.B)), 4.0)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        var mainPen = new Pen(new SolidColorBrush(_accent), 1.75)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };

        dc.DrawGeometry(null, glowPen, lineGeo);
        dc.DrawGeometry(null, mainPen, lineGeo);

        // 峰值印记虚线（当前 60 秒最高点）
        if (_showPeakLine && PeakValue >= 15)
        {
            var peakY = h - 2 - (PeakValue / 100.0) * (h - 6);
            var peakPen = new Pen(new SolidColorBrush(Color.FromArgb(88, _accent.R, _accent.G, _accent.B)), 0.9)
            {
                DashStyle = new DashStyle([2, 3], 0)
            };
            dc.DrawLine(peakPen, new Point(0, peakY), new Point(w, peakY));
        }

        // 末端实时亮点（随音乐能量轻微脉动）
        var last = points[^1];
        var haloR = 5.2 + _pulseBoost * 3.8;
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(70 + _pulseBoost * 55), _accent.R, _accent.G, _accent.B)), null, last, haloR, haloR);
        dc.DrawEllipse(new SolidColorBrush(Colors.White), new Pen(new SolidColorBrush(_accent), 1.4), last, 2.3, 2.3);
    }

    private static StreamGeometry BuildSmoothGeometry(Point[] pts, bool closedArea, double height)
    {
        var geo = new StreamGeometry();
        using var ctx = geo.Open();

        if (closedArea)
        {
            ctx.BeginFigure(new Point(pts[0].X, height), isFilled: true, isClosed: true);
            ctx.LineTo(pts[0], isStroked: false, isSmoothJoin: false);
        }
        else
        {
            ctx.BeginFigure(pts[0], isFilled: false, isClosed: false);
        }

        for (var i = 0; i < pts.Length - 1; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < pts.Length ? pts[i + 2] : p2;

            // Catmull-Rom 转三次贝塞尔控制点，曲线柔顺不尖锐
            var c1 = new Point(
                p1.X + (p2.X - p0.X) / 6.0,
                Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6.0, 2, height - 1));
            var c2 = new Point(
                p2.X - (p3.X - p1.X) / 6.0,
                Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6.0, 2, height - 1));

            ctx.BezierTo(c1, c2, p2, isStroked: !closedArea, isSmoothJoin: true);
        }

        if (closedArea)
            ctx.LineTo(new Point(pts[^1].X, height), isStroked: false, isSmoothJoin: false);

        geo.Freeze();
        return geo;
    }
}

/// <summary>现代发光圆环仪表（用于「双环极简」形态）。</summary>
internal sealed class RadialGaugeRing : FrameworkElement
{
    private double _percent;
    private Color _accent = Color.FromRgb(0x38, 0xBD, 0xF8);
    private bool _lightMode;

    public RadialGaugeRing()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    public void Update(double percent, Color accent, bool lightMode)
    {
        _percent = Math.Clamp(percent, 0, 100);
        _accent = accent;
        _lightMode = lightMode;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 12) return;

        var thickness = 7.5;
        var radius = (size - thickness - 6) / 2.0;
        var center = new Point(ActualWidth / 2.0, ActualHeight / 2.0);

        // 270 度开放圆弧（左下 135° 到右下 405°），仪表盘观感更利落
        const double startAngle = 135.0;
        const double sweepTotal = 270.0;

        var trackColor = _lightMode
            ? Color.FromArgb(30, 0x1E, 0x29, 0x3B)
            : Color.FromArgb(34, 0xFF, 0xFF, 0xFF);
        var trackPen = new Pen(new SolidColorBrush(trackColor), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawGeometry(null, trackPen, BuildArc(center, radius, startAngle, sweepTotal));

        var sweep = sweepTotal * (_percent / 100.0);
        if (sweep > 0.8)
        {
            var arcGeo = BuildArc(center, radius, startAngle, sweep);
            var glowPen = new Pen(new SolidColorBrush(Color.FromArgb(55, _accent.R, _accent.G, _accent.B)), thickness + 4.5)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            var activePen = new Pen(new SolidColorBrush(_accent), thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawGeometry(null, glowPen, arcGeo);
            dc.DrawGeometry(null, activePen, arcGeo);
        }
    }

    private static StreamGeometry BuildArc(Point center, double radius, double startDeg, double sweepDeg)
    {
        var startRad = startDeg * Math.PI / 180.0;
        var endRad = (startDeg + sweepDeg) * Math.PI / 180.0;

        var startPt = new Point(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        var endPt = new Point(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));

        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
        ctx.ArcTo(endPt, new Size(radius, radius), 0, sweepDeg > 180.0, SweepDirection.Clockwise, true, false);
        geo.Freeze();
        return geo;
    }
}
