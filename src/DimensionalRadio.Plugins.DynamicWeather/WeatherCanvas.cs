using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DimensionalRadio.Plugins.DynamicWeather;

/// <summary>
/// 动态天气粒子渲染画布：
/// 致敬 rocksdanister/weather 的设计思路，按天气类型渲染太阳光晕、星夜流星、多层飘云、
/// 斜向雨丝与水花溅射、雷电脉冲、正弦摇曳雪花与流动薄雾；拖拽窗口时粒子会受惯性偏移。
/// </summary>
internal sealed class WeatherCanvas : FrameworkElement
{
    private struct DropParticle
    {
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Size;
        public double Length;
        public double Alpha;
        public double Phase;
    }

    private struct CloudBand
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;
        public double Speed;
        public double Alpha;
    }

    private struct StarPoint
    {
        public double X;
        public double Y;
        public double Radius;
        public double Phase;
        public double Speed;
    }

    private struct SplashRing
    {
        public double X;
        public double Life;
        public double MaxRadius;
    }

    private readonly Random _rng = new();
    private readonly DispatcherTimer _timer;
    private readonly List<DropParticle> _particles = [];
    private readonly List<CloudBand> _clouds = [];
    private readonly List<StarPoint> _stars = [];
    private readonly List<SplashRing> _splashes = [];

    private WeatherKind _kind = WeatherKind.PartlyCloudy;
    private bool _isDay = true;
    private bool _enabled = true;
    private bool _lightMode;

    private double _elapsed;
    private double _inertiaX;
    private double _inertiaY;
    private double _audioPulse;
    private Point? _pointerPos;
    private double _lightningAlpha;
    private double _nextLightningAt = 4.5;
    private double _meteorX = -1;
    private double _meteorY = -1;
    private double _meteorLife;
    private double _nextMeteorAt = 6.0;
    private DateTime _lastTick = DateTime.UtcNow;

    /// <summary>由窗口注入的实时低频能量读取回调（0–1），用于音乐节拍联动。</summary>
    public Func<double>? ReadAudioEnergy { get; set; }

    public WeatherCanvas()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(25) // ~40fps 丝滑且低占用
        };
        _timer.Tick += OnTick;
        SizeChanged += (_, _) => RebuildParticles();
    }

    public void SetWeather(WeatherKind kind, bool isDay, bool enabled, bool lightMode)
    {
        var needRebuild = _kind != kind || _isDay != isDay;
        _kind = kind;
        _isDay = isDay;
        _enabled = enabled;
        _lightMode = lightMode;

        if (needRebuild)
            RebuildParticles();

        if (_enabled)
        {
            if (!_timer.IsEnabled)
            {
                _lastTick = DateTime.UtcNow;
                _timer.Start();
            }
        }
        else
        {
            _timer.Stop();
        }

        InvalidateVisual();
    }

    /// <summary>窗口被拖动时注入瞬时速度，让雨雪粒子产生真实的物理惯性。</summary>
    public void InjectWindowVelocity(double dx, double dy)
    {
        if (!_enabled) return;
        _inertiaX = Math.Clamp(_inertiaX - dx * 5.5, -240, 240);
        _inertiaY = Math.Clamp(_inertiaY - dy * 3.5, -140, 140);
    }

    /// <summary>更新画布内鼠标位置，用于微弱风场排斥互动；移出传 null。</summary>
    public void SetPointer(Point? position) => _pointerPos = position;

    public void Stop() => _timer.Stop();

    private void RebuildParticles()
    {
        var w = Math.Max(ActualWidth, 300);
        var h = Math.Max(ActualHeight, 150);

        _particles.Clear();
        _clouds.Clear();
        _stars.Clear();
        _splashes.Clear();

        if (!_isDay && (_kind is WeatherKind.Clear or WeatherKind.PartlyCloudy))
        {
            for (var i = 0; i < 28; i++)
            {
                _stars.Add(new StarPoint
                {
                    X = _rng.NextDouble() * w,
                    Y = _rng.NextDouble() * h * 0.72,
                    Radius = 0.7 + _rng.NextDouble() * 1.4,
                    Phase = _rng.NextDouble() * Math.PI * 2,
                    Speed = 1.2 + _rng.NextDouble() * 2.2
                });
            }
        }

        if (_kind is WeatherKind.PartlyCloudy or WeatherKind.Cloudy or WeatherKind.Fog
            or WeatherKind.LightRain or WeatherKind.HeavyRain or WeatherKind.Thunderstorm)
        {
            var cloudCount = _kind == WeatherKind.Fog ? 5 : 4;
            for (var i = 0; i < cloudCount; i++)
            {
                _clouds.Add(new CloudBand
                {
                    X = _rng.NextDouble() * (w + 140) - 70,
                    Y = _kind == WeatherKind.Fog
                        ? h * (0.25 + i * 0.16)
                        : -16 + i * (h * 0.14),
                    Width = 110 + _rng.NextDouble() * 130,
                    Height = _kind == WeatherKind.Fog ? 34 + _rng.NextDouble() * 20 : 42 + _rng.NextDouble() * 26,
                    Speed = 6 + _rng.NextDouble() * 12,
                    Alpha = _kind == WeatherKind.Fog ? 0.14 + _rng.NextDouble() * 0.10 : 0.11 + _rng.NextDouble() * 0.10
                });
            }
        }

        if (_kind == WeatherKind.Clear && _isDay)
        {
            // 暖阳下缓缓漂浮的微光尘粒
            for (var i = 0; i < 16; i++)
            {
                _particles.Add(new DropParticle
                {
                    X = _rng.NextDouble() * w,
                    Y = _rng.NextDouble() * h,
                    Vx = -4 + _rng.NextDouble() * 8,
                    Vy = -(5 + _rng.NextDouble() * 10),
                    Size = 1.2 + _rng.NextDouble() * 2.0,
                    Alpha = 0.16 + _rng.NextDouble() * 0.28,
                    Phase = _rng.NextDouble() * Math.PI * 2
                });
            }
            return;
        }

        if (_kind is WeatherKind.LightRain or WeatherKind.HeavyRain or WeatherKind.Thunderstorm or WeatherKind.Sleet)
        {
            var count = _kind switch
            {
                WeatherKind.Thunderstorm => 52,
                WeatherKind.HeavyRain => 44,
                WeatherKind.Sleet => 32,
                _ => 26
            };
            var baseSpeed = _kind == WeatherKind.LightRain ? 210 : 320;
            for (var i = 0; i < count; i++)
            {
                var depth = 0.55 + _rng.NextDouble() * 0.75;
                _particles.Add(new DropParticle
                {
                    X = _rng.NextDouble() * w,
                    Y = _rng.NextDouble() * h,
                    Vx = -32 * depth,
                    Vy = (baseSpeed + _rng.NextDouble() * 110) * depth,
                    Size = 0.9 + depth * 0.7,
                    Length = (10 + _rng.NextDouble() * 12) * depth,
                    Alpha = 0.24 + depth * 0.34,
                    Phase = _rng.NextDouble() * Math.PI * 2
                });
            }
            return;
        }

        if (_kind == WeatherKind.Snow)
        {
            for (var i = 0; i < 38; i++)
            {
                var depth = 0.45 + _rng.NextDouble() * 0.85;
                _particles.Add(new DropParticle
                {
                    X = _rng.NextDouble() * w,
                    Y = _rng.NextDouble() * h,
                    Vx = -6 + _rng.NextDouble() * 12,
                    Vy = (22 + _rng.NextDouble() * 34) * depth,
                    Size = 1.4 + depth * 2.4,
                    Alpha = 0.30 + depth * 0.50,
                    Phase = _rng.NextDouble() * Math.PI * 2
                });
            }
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.005, 0.08);
        _lastTick = now;
        _elapsed += dt;

        // 音乐低频能量平滑追踪（快速抬起、柔和回落）
        var rawEnergy = ReadAudioEnergy?.Invoke() ?? 0;
        var targetPulse = Math.Clamp(rawEnergy, 0, 1);
        _audioPulse = targetPulse > _audioPulse
            ? _audioPulse + (targetPulse - _audioPulse) * Math.Min(1.0, dt * 18.0)
            : _audioPulse + (targetPulse - _audioPulse) * Math.Min(1.0, dt * 6.5);

        // 拖拽惯性阻尼衰减
        var damp = Math.Exp(-dt * 5.2);
        _inertiaX *= damp;
        _inertiaY *= damp;
        if (Math.Abs(_inertiaX) < 0.5) _inertiaX = 0;
        if (Math.Abs(_inertiaY) < 0.5) _inertiaY = 0;

        var w = Math.Max(ActualWidth, 300);
        var h = Math.Max(ActualHeight, 150);

        for (var i = 0; i < _clouds.Count; i++)
        {
            var c = _clouds[i];
            c.X += (c.Speed * (1.0 + _audioPulse * 0.45) + _inertiaX * 0.08) * dt;
            if (c.X > w + 40) c.X = -c.Width - 20;
            if (c.X < -c.Width - 60) c.X = w + 20;
            _clouds[i] = c;
        }

        var isRain = _kind is WeatherKind.LightRain or WeatherKind.HeavyRain or WeatherKind.Thunderstorm;
        var isSnow = _kind is WeatherKind.Snow or WeatherKind.Sleet;
        var speedBoost = 1.0 + _audioPulse * 0.65;

        for (var i = 0; i < _particles.Count; i++)
        {
            var p = _particles[i];

            // 鼠标悬停微弱风场排斥：光标划过时粒子轻柔散开
            double repulseX = 0;
            double repulseY = 0;
            if (_pointerPos is { } ptr)
            {
                var dx = p.X - ptr.X;
                var dy = p.Y - ptr.Y;
                var distSq = dx * dx + dy * dy;
                const double radius = 58.0;
                if (distSq > 4 && distSq < radius * radius)
                {
                    var dist = Math.Sqrt(distSq);
                    var force = (1.0 - dist / radius) * 145.0;
                    repulseX = (dx / dist) * force;
                    repulseY = (dy / dist) * force * 0.6;
                }
            }

            if (isRain)
            {
                p.X += (p.Vx * speedBoost + _inertiaX * 0.85 + repulseX) * dt;
                p.Y += (p.Vy * speedBoost + _inertiaY * 0.55 + repulseY) * dt;
                if (p.Y > h + 8)
                {
                    if (_splashes.Count < 14 && _rng.NextDouble() < 0.35)
                    {
                        _splashes.Add(new SplashRing
                        {
                            X = Math.Clamp(p.X, 12, w - 12),
                            Life = 1.0,
                            MaxRadius = 4 + _rng.NextDouble() * 5
                        });
                    }
                    p.Y = -p.Length - _rng.NextDouble() * 24;
                    p.X = _rng.NextDouble() * (w + 60) - 20;
                }
                if (p.X < -30) p.X = w + 20;
                if (p.X > w + 30) p.X = -20;
            }
            else if (isSnow)
            {
                var sway = Math.Sin(_elapsed * 1.9 + p.Phase) * (18 + _audioPulse * 14);
                p.X += (p.Vx + sway + _inertiaX * 0.55 + repulseX) * dt;
                p.Y += (p.Vy * (1.0 + _audioPulse * 0.4) + _inertiaY * 0.35 + repulseY) * dt;
                if (p.Y > h + 8)
                {
                    p.Y = -8;
                    p.X = _rng.NextDouble() * w;
                }
                if (p.X < -10) p.X = w + 8;
                if (p.X > w + 10) p.X = -8;
            }
            else
            {
                p.X += (p.Vx + Math.Sin(_elapsed + p.Phase) * 4 + _inertiaX * 0.25 + repulseX) * dt;
                p.Y += (p.Vy * (1.0 + _audioPulse * 0.9) + _inertiaY * 0.25 + repulseY) * dt;
                if (p.Y < -6)
                {
                    p.Y = h + 6;
                    p.X = _rng.NextDouble() * w;
                }
            }
            _particles[i] = p;
        }

        for (var i = _splashes.Count - 1; i >= 0; i--)
        {
            var s = _splashes[i];
            s.Life -= dt * 3.4;
            if (s.Life <= 0) _splashes.RemoveAt(i);
            else _splashes[i] = s;
        }

        // 雷阵雨闪电（重低音强鼓点也可偶发微闪）
        if (_kind == WeatherKind.Thunderstorm)
        {
            _lightningAlpha = Math.Max(0, _lightningAlpha - dt * 3.2);
            if (_elapsed >= _nextLightningAt || (_audioPulse > 0.72 && _lightningAlpha < 0.05 && _rng.NextDouble() < 0.12))
            {
                _lightningAlpha = 0.55 + _rng.NextDouble() * 0.35;
                _nextLightningAt = _elapsed + 3.2 + _rng.NextDouble() * 5.8;
            }
        }
        else
        {
            _lightningAlpha = 0;
        }

        // 晴夜偶发流星（强节拍下更容易划过）
        if (!_isDay && _kind == WeatherKind.Clear)
        {
            if (_meteorLife > 0)
            {
                _meteorX += 260 * dt;
                _meteorY += 105 * dt;
                _meteorLife -= dt * 1.5;
            }
            else if (_elapsed >= _nextMeteorAt || (_audioPulse > 0.68 && _rng.NextDouble() < 0.06))
            {
                _meteorX = w * (0.1 + _rng.NextDouble() * 0.45);
                _meteorY = h * (0.06 + _rng.NextDouble() * 0.22);
                _meteorLife = 1.0;
                _nextMeteorAt = _elapsed + 5.5 + _rng.NextDouble() * 8.0;
            }
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        // 1. 太阳柔和光晕 / 新月星夜
        if (_kind is WeatherKind.Clear or WeatherKind.PartlyCloudy)
        {
            if (_isDay)
            {
                var cx = w * 0.84;
                var cy = h * 0.20;
                var pulse = 1.0 + Math.Sin(_elapsed * 1.4) * 0.06 + _audioPulse * 0.24;
                var r = 68 * pulse;
                var glow = new RadialGradientBrush
                {
                    GradientOrigin = new Point(0.5, 0.5),
                    Center = new Point(0.5, 0.5),
                    RadiusX = 0.5,
                    RadiusY = 0.5
                };
                glow.GradientStops.Add(new GradientStop(Color.FromArgb(105, 0xFF, 0xE2, 0x8A), 0.0));
                glow.GradientStops.Add(new GradientStop(Color.FromArgb(42, 0xFF, 0xB8, 0x4D), 0.48));
                glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xFF, 0xB8, 0x4D), 1.0));
                dc.DrawEllipse(glow, null, new Point(cx, cy), r, r);

                // 缓慢旋转的柔和光线
                var rayPen = new Pen(new SolidColorBrush(Color.FromArgb(30, 0xFF, 0xEE, 0xB0)), 1.6);
                for (var i = 0; i < 8; i++)
                {
                    var angle = _elapsed * 0.14 + i * Math.PI / 4.0;
                    var p1 = new Point(cx + Math.Cos(angle) * 22, cy + Math.Sin(angle) * 22);
                    var p2 = new Point(cx + Math.Cos(angle) * 52, cy + Math.Sin(angle) * 52);
                    dc.DrawLine(rayPen, p1, p2);
                }
            }
            else
            {
                // 闪烁星辰（随音乐轻微增亮）
                foreach (var s in _stars)
                {
                    var twinkle = 0.35 + 0.65 * (0.5 + 0.5 * Math.Sin(_elapsed * s.Speed + s.Phase));
                    var alpha = (byte)Math.Clamp((twinkle + _audioPulse * 0.32) * 210, 20, 240);
                    dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(alpha, 0xE8, 0xF2, 0xFF)), null,
                        new Point(s.X, s.Y), s.Radius * (1.0 + _audioPulse * 0.25), s.Radius * (1.0 + _audioPulse * 0.25));
                }

                // 偶发流星
                if (_meteorLife > 0)
                {
                    var a = (byte)Math.Clamp(_meteorLife * 210, 0, 220);
                    var pen = new Pen(new SolidColorBrush(Color.FromArgb(a, 0xD8, 0xEE, 0xFF)), 1.5);
                    dc.DrawLine(pen, new Point(_meteorX, _meteorY), new Point(_meteorX - 36, _meteorY - 14));
                }
            }
        }

        // 2. 多层飘云 / 薄雾
        foreach (var c in _clouds)
        {
            var baseRgb = _lightMode
                ? Color.FromRgb(0x66, 0x7A, 0x99)
                : Color.FromRgb(0xFF, 0xFF, 0xFF);
            var alpha = (byte)Math.Clamp(c.Alpha * 255, 10, 80);
            var brush = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, baseRgb.R, baseRgb.G, baseRgb.B), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, baseRgb.R, baseRgb.G, baseRgb.B), 1));
            dc.DrawEllipse(brush, null, new Point(c.X + c.Width * 0.5, c.Y + c.Height * 0.5),
                c.Width * 0.55, c.Height * 0.55);
        }

        // 3. 粒子（雨丝 / 雪花 / 暖阳微尘）
        var isRain = _kind is WeatherKind.LightRain or WeatherKind.HeavyRain or WeatherKind.Thunderstorm;
        var particleColor = _lightMode
            ? Color.FromRgb(0x3B, 0x73, 0xB8)
            : Color.FromRgb(0xDF, 0xF1, 0xFF);

        if (isRain)
        {
            var tilt = -0.14 + Math.Clamp(_inertiaX / 600.0, -0.45, 0.45);
            foreach (var p in _particles)
            {
                var a = (byte)Math.Clamp(p.Alpha * 255, 25, 185);
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(a, particleColor.R, particleColor.G, particleColor.B)), p.Size)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                var dx = p.Length * tilt;
                dc.DrawLine(pen, new Point(p.X, p.Y), new Point(p.X + dx, p.Y + p.Length));
            }

            // 底部水花涟漪
            foreach (var s in _splashes)
            {
                var progress = 1.0 - s.Life;
                var radius = 1.5 + progress * s.MaxRadius;
                var a = (byte)Math.Clamp(s.Life * 110, 0, 110);
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(a, particleColor.R, particleColor.G, particleColor.B)), 0.9);
                dc.DrawEllipse(null, pen, new Point(s.X, h - 3), radius, radius * 0.35);
            }
        }
        else if (_kind is WeatherKind.Snow or WeatherKind.Sleet)
        {
            var snowColor = _lightMode ? Color.FromRgb(0x6B, 0x8F, 0xBD) : Colors.White;
            foreach (var p in _particles)
            {
                var a = (byte)Math.Clamp(p.Alpha * 255, 35, 220);
                var brush = new SolidColorBrush(Color.FromArgb(a, snowColor.R, snowColor.G, snowColor.B));
                dc.DrawEllipse(brush, null, new Point(p.X, p.Y), p.Size, p.Size);
            }
        }
        else if (_kind == WeatherKind.Clear && _isDay)
        {
            foreach (var p in _particles)
            {
                var a = (byte)Math.Clamp(p.Alpha * 255, 20, 120);
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(a, 0xFF, 0xEE, 0xB8)), null,
                    new Point(p.X, p.Y), p.Size, p.Size);
            }
        }

        // 4. 雷阵雨闪电高光层
        if (_lightningAlpha > 0.01)
        {
            var a = (byte)Math.Clamp(_lightningAlpha * 115, 0, 120);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(a, 0xDF, 0xEC, 0xFF)), null, new Rect(0, 0, w, h));
        }
    }
}
