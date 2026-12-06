using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 首次启动三页引导窗：
/// 1. 品牌 LOGO 与欢迎；
/// 2. 主程序隐私政策（直接渲染 PRIVACY.md，同意后继续）；
/// 3. 基础偏好设置（外观配色实时预览、插件仓库线路、浏览器 SMTC 过滤、切歌通知）。
/// </summary>
public partial class OnboardingWindow : Window
{
    private readonly RadioSettings _settings;
    private readonly Action<RadioSettings> _onSave;
    private readonly bool _isReopen;
    private readonly Grid[] _pages;
    private readonly TranslateTransform[] _slides;
    private readonly Border[] _dots;
    private bool _initializing = true;
    private int _step;

    public OnboardingWindow(RadioSettings settings, Action<RadioSettings> onSave, bool isReopen = false)
    {
        InitializeComponent();
        _settings = settings;
        _onSave = onSave;
        _isReopen = isReopen;
        _pages = [PageWelcome, PagePrivacy, PageSetup, PageGuide];
        _slides = [PageWelcomeSlide, PagePrivacySlide, PageSetupSlide, PageGuideSlide];
        _dots = [Dot0, Dot1, Dot2, Dot3];

        LoadPrivacyDocument();
        LoadInitialPreferences();
        _initializing = false;

        UpdateStepUi(animate: false, forward: true);
    }

    private void LoadPrivacyDocument()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "PRIVACY.md");
        var markdown = File.Exists(path)
            ? File.ReadAllText(path)
            : "# 隐私政策\n\n次元电台是一款本地运行的桌面程序，没有账号体系，没有遥测上报。";
        PrivacyViewer.Document = TextContentWindow.RenderMarkdown(markdown);
    }

    private void LoadInitialPreferences()
    {
        if (string.Equals(_settings.ColorScheme, "Light", StringComparison.OrdinalIgnoreCase))
            LightSchemeRadio.IsChecked = true;
        else
            DarkSchemeRadio.IsChecked = true;

        MirrorCombo.ItemsSource = new[]
        {
            "GitHub 直连",
            "jsDelivr 加速",
            "gh-proxy 镜像"
        };
        MirrorCombo.SelectedIndex = _settings.PluginMirror switch
        {
            PluginMirror.JsDelivr => 1,
            PluginMirror.GhProxy => 2,
            _ => 0
        };

        IgnoreBrowserCheck.IsChecked = _settings.IgnoreBrowserSmtc;
        TrackToastCheck.IsChecked = _settings.TrackToastEnabled;
        TelemetryCheck.IsChecked = _settings.TelemetryEnabled;
        VsrCheck.IsChecked = _settings.EnableVsr;
        DownloadDirectoryBox.Text = _settings.DownloadDirectory;
    }

    private void BrowseDownloadDirectoryClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择视频壁纸下载目录",
            InitialDirectory = Directory.Exists(_settings.VideoDirectory) ? _settings.VideoDirectory : string.Empty
        };

        if (dialog.ShowDialog(this) == true)
        {
            DownloadDirectoryBox.Text = dialog.FolderName;
        }
    }

    private void SchemeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        var scheme = LightSchemeRadio.IsChecked == true ? "Light" : "Dark";
        _settings.ColorScheme = scheme;
        App.ApplyColorScheme(scheme);

        // 切换配色后重绘隐私政策文档，让正文颜色同步贴合当前主题。
        LoadPrivacyDocument();
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (_step <= 0) return;
        _step--;
        UpdateStepUi(animate: true, forward: false);
    }

    private void NextClicked(object sender, RoutedEventArgs e)
    {
        if (_step < _pages.Length - 1)
        {
            _step++;
            UpdateStepUi(animate: true, forward: true);
            return;
        }

        ApplyAndSavePreferences();
        DialogResult = true;
        Close();
    }

    private void DeclineClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ApplyAndSavePreferences()
    {
        _settings.ColorScheme = LightSchemeRadio.IsChecked == true ? "Light" : "Dark";
        _settings.PluginMirror = MirrorCombo.SelectedIndex switch
        {
            1 => PluginMirror.JsDelivr,
            2 => PluginMirror.GhProxy,
            _ => PluginMirror.GitHub
        };
        _settings.IgnoreBrowserSmtc = IgnoreBrowserCheck.IsChecked == true;
        _settings.TrackToastEnabled = TrackToastCheck.IsChecked == true;
        _settings.TelemetryEnabled = TelemetryCheck.IsChecked == true;
        _settings.EnableVsr = VsrCheck.IsChecked == true;
        _settings.DownloadDirectory = DownloadDirectoryBox.Text.Trim();
        _settings.OnboardingCompleted = true;
        _onSave(_settings);
    }

    private void UpdateStepUi(bool animate, bool forward)
    {
        StepCaption.Text = _step switch
        {
            0 => "1 / 4 · 欢迎",
            1 => "2 / 4 · 隐私政策",
            2 => "3 / 4 · 基础偏好",
            _ => "4 / 4 · 快速上手"
        };

        BackButton.Visibility = _step > 0 ? Visibility.Visible : Visibility.Collapsed;
        DeclineButton.Visibility = _step == 1 && !_isReopen ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = _step switch
        {
            0 => "开始配置",
            1 => _isReopen ? "下一步" : "同意并继续",
            2 => "下一步",
            _ => _isReopen ? "完成" : "进入次元电台"
        };

        var accent = (Brush)Application.Current.FindResource("AccentBrush");
        var border = (Brush)Application.Current.FindResource("BorderBrush");
        for (var i = 0; i < _dots.Length; i++)
        {
            _dots[i].Width = i == _step ? 22 : 6;
            _dots[i].Background = i == _step ? accent : border;
        }

        for (var i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == _step ? Visibility.Visible : Visibility.Collapsed;

        if (!animate) return;

        var page = _pages[_step];
        var slide = _slides[_step];
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(240);

        page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(forward ? 28 : -28, 0, duration) { EasingFunction = ease });
    }
}
