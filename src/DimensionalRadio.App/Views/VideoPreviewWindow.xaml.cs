using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>基于内置 libmpv 的本地视频预览播放器弹窗。</summary>
public partial class VideoPreviewWindow : Window
{
    private readonly string _videoPath;
    private readonly MpvPreviewPlayer _player;
    private readonly DispatcherTimer _timer;
    private bool _seeking;
    private bool _ready;

    public VideoPreviewWindow(string videoPath, string? qualityLabel, RadioRuntime runtime)
    {
        _videoPath = videoPath;
        InitializeComponent();

        TitleText.Text = Path.GetFileName(videoPath);
        if (!string.IsNullOrWhiteSpace(qualityLabel))
        {
            QualityText.Text = qualityLabel;
            QualityBadge.Visibility = Visibility.Visible;
        }

        var settings = runtime.Settings;
        var quality = new MpvQualityOptions(settings.EnableVsr, settings.EnableRtxHdr, settings.EnableNis);
        _player = new MpvPreviewPlayer(
            MpvLibrary.ResolvePath(),
            settings.PreviewVolume,
            settings.PreviewMuted,
            speed: 1,
            quality: quality);

        VolumeSlider.Value = settings.PreviewVolume;
        UpdateMuteIcon(settings.PreviewMuted);
        _ready = true;

        PlayerHost.HandleCreated += handle =>
        {
            if (!_player.Attach(handle))
            {
                OverlayHint.Text = "视频引擎启动失败";
                return;
            }

            if (!_player.Play(_videoPath))
            {
                OverlayHint.Text = "无法播放该视频";
                return;
            }

            OverlayHint.Text = string.Empty;
            SetPlayingIcon(true);
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateProgress();
        _timer.Start();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void PlayPauseClicked(object sender, RoutedEventArgs e)
    {
        if (_player.Ended)
        {
            _player.Play(_videoPath);
            SetPlayingIcon(true);
            SeekSlider.Value = 0;
            return;
        }

        var paused = !_player.IsPaused;
        _player.SetPaused(paused);
        SetPlayingIcon(!paused);
    }

    private void RewindClicked(object sender, RoutedEventArgs e) => _player.SeekRelative(-5);

    private void ForwardClicked(object sender, RoutedEventArgs e) => _player.SeekRelative(5);

    private void MuteClicked(object sender, RoutedEventArgs e)
    {
        var muted = !_player.Muted;
        _player.Muted = muted;
        UpdateMuteIcon(muted);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        _player.Volume = e.NewValue;
        if (e.NewValue > 0 && _player.Muted)
        {
            _player.Muted = false;
            UpdateMuteIcon(false);
        }
    }

    private void OnSeekStart(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekEnd(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        _player.SeekAbsolute(SeekSlider.Value);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                e.Handled = true;
                PlayPauseClicked(this, new RoutedEventArgs());
                break;
            case Key.Left:
                e.Handled = true;
                _player.SeekRelative(-5);
                break;
            case Key.Right:
                e.Handled = true;
                _player.SeekRelative(5);
                break;
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
        }
    }

    private void UpdateProgress()
    {
        _player.Pump();

        if (_player.Ended)
        {
            SetPlayingIcon(false);
            SeekSlider.Value = SeekSlider.Maximum;
            return;
        }

        var duration = _player.Duration;
        var position = _player.Position ?? 0;

        if (!_seeking && duration is > 0)
        {
            SeekSlider.Maximum = duration.Value;
            SeekSlider.Value = Math.Clamp(position, 0, duration.Value);
        }

        TimeText.Text = $"{FormatTime(position)} / {FormatTime(duration ?? 0)}";
    }

    private void SetPlayingIcon(bool playing) => PlayPauseIcon.Text = playing ? "\uE769" : "\uE768";

    private void UpdateMuteIcon(bool muted) => MuteIcon.Text = muted ? "\uE74F" : "\uE767";

    private static string FormatTime(double seconds)
    {
        var total = Math.Max(0, (int)Math.Floor(seconds));
        return $"{total / 60:00}:{total % 60:00}";
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _timer.Stop();
        _player.Stop();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _player.Dispose();
        base.OnClosed(e);
    }
}
