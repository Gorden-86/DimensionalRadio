using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.Views;

public partial class NowPlayingView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly SpectrumVisualTheme AreaTheme = new(
        UseMasks: true,
        ShowPeakMarkers: false,
        BarBaseOpacity: 0.72,
        DotOpacity: 0.9,
        UnlitPixelOpacity: 0);

    private const double SpectrumHeightDip = 112;
    private const int SpectrumSensitivityPercent = 100;

    private NowPlayingViewModel? _boundVm;
    private readonly DispatcherTimer _spectrumTimer;
    private SpectrumVisualSet? _visuals;
    private SpectrumBandFollower[] _followers = [];
    private float[] _rawLevels = [];
    private float[] _mirroredLevels = [];
    private float[] _renderLevels = [];
    private double _lastSpectrumWidth;
    private int _rawBandCount;
    private DateTimeOffset _lastTickAt;

    public NowPlayingView()
    {
        InitializeComponent();

        _spectrumTimer = new DispatcherTimer { Interval = SpectrumMotion.FrameInterval };
        _spectrumTimer.Tick += OnSpectrumTick;

        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateSpectrumRunning();
        SpectrumCanvas.SizeChanged += OnSpectrumSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.ThemeChanged += ApplySpectrumBrush;
        RebuildSpectrumIfNeeded(force: true);
        UpdateSpectrumRunning();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        App.ThemeChanged -= ApplySpectrumBrush;
        _spectrumTimer.Stop();
        Unhook();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundVm = e.NewValue as NowPlayingViewModel;
        if (_boundVm is not null) _boundVm.PropertyChanged += OnVmPropertyChanged;
        ApplySpectrumBrush();
        UpdateSpectrumRunning();
    }

    private void Unhook()
    {
        if (_boundVm is null) return;
        _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NowPlayingViewModel.Cover)) return;

        // 切歌换封面时柔和淡入，不闪屏，同时刷新面积频谱的封面跟随色。
        CoverArt.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = EaseOut });
        ApplySpectrumBrush();
    }

    private void OnSpectrumSizeChanged(object sender, SizeChangedEventArgs e) =>
        RebuildSpectrumIfNeeded(force: false);

    private void UpdateSpectrumRunning()
    {
        var shouldRun = IsLoaded && IsVisible && _boundVm is not null;
        if (shouldRun)
        {
            if (!_spectrumTimer.IsEnabled)
            {
                _lastTickAt = DateTimeOffset.Now;
                RebuildSpectrumIfNeeded(force: false);
                _spectrumTimer.Start();
            }
        }
        else if (_spectrumTimer.IsEnabled)
        {
            _spectrumTimer.Stop();
        }
    }

    /// <summary>
    /// 按画布宽度动态调整采样段数（窗口越宽柱数成倍加密，镜像后 32–128 段），
    /// 保证从常规窗口到 4K 全屏都线条细腻不锯齿。
    /// </summary>
    private void RebuildSpectrumIfNeeded(bool force)
    {
        var width = SpectrumCanvas.ActualWidth;
        if (width < 40) return;

        var rawBands = Math.Clamp((int)Math.Round(width / 22.0), 16, 64);
        if (!force && _visuals is not null && rawBands == _rawBandCount && Math.Abs(width - _lastSpectrumWidth) < 4)
            return;

        _lastSpectrumWidth = width;
        _rawBandCount = rawBands;
        var displayBands = rawBands * 2;

        if (_followers.Length != displayBands)
        {
            _followers = new SpectrumBandFollower[displayBands];
            _rawLevels = new float[rawBands];
            _mirroredLevels = new float[displayBands];
            _renderLevels = new float[displayBands];
        }

        _visuals = new SpectrumVisualSet(
            SpectrumCanvas,
            SpectrumStyle.Area,
            displayBands,
            SpectrumHeightDip,
            ResolveSpectrumBrush(),
            AreaTheme,
            SpectrumSensitivityPercent,
            showPeakMarkers: false,
            spanWidthDip: width);

        _visuals.ApplyLevels(_renderLevels, animate: false);
    }

    private void ApplySpectrumBrush()
    {
        if (_visuals is null) return;
        _visuals.ApplyForeground(ResolveSpectrumBrush(), AreaTheme);
    }

    private Brush ResolveSpectrumBrush()
    {
        if (_boundVm is { SpectrumFollowsCover: true } && _boundVm.GetCoverAccentColor() is { } accent)
        {
            var brush = new SolidColorBrush(accent);
            brush.Freeze();
            return brush;
        }

        if (TryFindResource("AccentBrush") is Brush themeBrush)
            return themeBrush;

        return Brushes.CornflowerBlue;
    }

    private void OnSpectrumTick(object? sender, EventArgs e)
    {
        if (_boundVm is null) return;
        if (_visuals is null)
        {
            RebuildSpectrumIfNeeded(force: true);
            if (_visuals is null) return;
        }

        var now = DateTimeOffset.Now;
        var elapsed = now - _lastTickAt;
        _lastTickAt = now;
        if (elapsed > SpectrumMotion.MaximumFrameElapsed) elapsed = SpectrumMotion.MaximumFrameElapsed;

        // 仅在真正播放时读取音频频谱；暂停或无音频时平滑回落到 0。
        if (!_boundVm.ReadAudioSpectrum(_rawLevels))
            Array.Clear(_rawLevels);

        // 左右对称镜像展开 + 软压缩：小音量保留起伏，高潮峰值平滑收敛在 88% 以内，避免顶边硬削平。
        var rawCount = _rawLevels.Length;
        for (var i = 0; i < rawCount; i++)
        {
            var level = MathF.Tanh(Math.Max(0f, _rawLevels[i]) * 1.15f) * 0.88f;
            _mirroredLevels[rawCount - 1 - i] = level;
            _mirroredLevels[rawCount + i] = level;
        }

        for (var i = 0; i < _followers.Length; i++)
        {
            _followers[i].Advance(_mirroredLevels[i], elapsed, SpectrumMotion.FastDuration);
            _renderLevels[i] = _followers[i].Level;
        }

        _visuals.ApplyLevels(_renderLevels, animate: false);
    }
}
