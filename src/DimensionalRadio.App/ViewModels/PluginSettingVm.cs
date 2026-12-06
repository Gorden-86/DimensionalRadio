using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.ViewModels;

/// <summary>
/// 设置页里的一个插件设置项。
///
/// 三种类型各有一个属性，界面按 IsText / IsFlag / IsChoice 决定显示哪个控件。
/// 凭据项（扫码登录存进来的 cookie）默认收起不明文，旁边带眼睛和复制/粘贴。
/// 构造时灌初始值不会触发保存 —— 那时候 _loading 还是 true。
/// </summary>
public sealed partial class PluginSettingVm : ObservableObject
{
    private readonly Action<string> _changed;
    private readonly bool _loading = true;

    public PluginSettingVm(PluginSetting setting, string value, Action<string> changed)
    {
        Setting = setting;
        _changed = changed;

        _text = value;
        _flag = value is "1" or "true" or "True";
        _choice = value;

        _loading = false;
    }

    public PluginSetting Setting { get; }

    public string Label => Setting.Label;

    public string Description => Setting.Description;

    /// <summary>Description 洗成空串的项，说明行整行不占位。</summary>
    public bool HasDescription => Setting.Description.Length > 0;

    /// <summary>开关项说明内联到开关左边，行高不撑开，开关间距保持均匀。</summary>
    public bool ShowsInlineDescription => IsFlag && HasDescription;

    /// <summary>下拉、颜色、凭据这些控件占整行的项，说明放控件下面。</summary>
    public bool ShowsBelowDescription => !IsFlag && HasDescription;

    public bool IsText => Setting.Type == PluginSettingType.Text;

    public bool IsFlag => Setting.Type == PluginSettingType.Flag;

    public bool IsChoice => Setting.Type == PluginSettingType.Choice;

    public bool IsColor => Setting.Type == PluginSettingType.Color;

    public bool IsFolders => Setting.Type == PluginSettingType.Folders;

    /// <summary>目录列表项（英文分号分隔），供 Folders 控件逐条展示与单项移除。</summary>
    public IReadOnlyList<string> FolderList => string.IsNullOrWhiteSpace(Text)
        ? []
        : Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public bool HasFolders => FolderList.Count > 0;

    public bool NoFolders => !HasFolders;

    public void AddFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        var list = FolderList.ToList();
        if (list.Any(item => string.Equals(item, folder.Trim(), StringComparison.OrdinalIgnoreCase))) return;
        list.Add(folder.Trim());
        Text = string.Join(';', list);
    }

    public void RemoveFolder(string folder)
    {
        var list = FolderList
            .Where(item => !string.Equals(item, folder, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Text = string.Join(';', list);
    }

    /// <summary>颜色项的色块：把存的 hex 转成画刷，解析不了就白。Text 一变跟着刷。</summary>
    public Brush Swatch
    {
        get
        {
            try
            {
                var color = (Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(Text) ? "#FFFFFF" : Text);
                return new SolidColorBrush(color);
            }
            catch (FormatException)
            {
                return Brushes.White;
            }
        }
    }

    public IReadOnlyList<string> Choices => Setting.Choices ?? [];

    /// <summary>
    /// 凭据项：key 固定是 cookie，扫码登录流程写死的约定。敏感内容默认收着，眼睛才展开。
    /// </summary>
    public bool IsCredential => Setting.Key == "cookie";

    public bool HasValue => !string.IsNullOrWhiteSpace(Text);

    /// <summary>收起且有内容：显示一行"凭据已保存"摘要，不明文。</summary>
    public bool ShowsCredentialSummary => IsCredential && !ShowCredential && HasValue;

    /// <summary>输入框什么时候显示：普通文本项常显；凭据项展开了、或者还没内容要粘，才显示。</summary>
    public bool ShowsCredentialBox => IsText && (!IsCredential || ShowCredential || !HasValue);

    /// <summary>眼睛的提示跟着状态走。</summary>
    public string EyeHint => ShowCredential ? "隐藏凭据" : "显示凭据";

    /// <summary>剪贴板按钮的提示：有内容是复制，没内容是粘贴。</summary>
    public string ClipboardHint => HasValue ? "复制凭据" : "粘贴凭据";

    [ObservableProperty] private string _text;
    [ObservableProperty] private bool _flag;
    [ObservableProperty] private string _choice;
    [ObservableProperty] private bool _showCredential;

    /// <summary>
    /// 同插件有"启用"开关时，开关关着其余项都该灰掉。开关自己恒为可用，
    /// 由宿主在组装和开关变化时调 <see cref="SetControlEnabled"/> 维护。
    /// </summary>
    public bool IsControlEnabled { get; private set; } = true;

    public void SetControlEnabled(bool enabled)
    {
        if (IsControlEnabled == enabled) return;

        IsControlEnabled = enabled;
        OnPropertyChanged(nameof(IsControlEnabled));
    }

    /// <summary>
    /// 条件显示的绑定：盯住声明里「key=值」指向的那个设置项，它的值相等这一项才显示。
    /// 只有声明了 ShowWhen 的项才会被组装时调进来。
    /// </summary>
    public void BindVisibility(PluginSettingVm master, string expected)
    {
        master.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not (nameof(Text) or nameof(Flag) or nameof(Choice))) return;

            OnPropertyChanged(nameof(IsVisible));
        };

        _showWhenMaster = master;
        _showWhenExpected = expected;
    }

    private PluginSettingVm? _showWhenMaster;
    private string? _showWhenExpected;

    /// <summary>没声明条件就恒显示；声明了就按主项当前值算。</summary>
    public bool IsVisible
    {
        get
        {
            if (_showWhenMaster is null || _showWhenExpected is null) return true;

            var current = _showWhenMaster.IsFlag
                ? _showWhenMaster.Flag.ToString().ToLowerInvariant()
                : _showWhenMaster.IsChoice ? _showWhenMaster.Choice : _showWhenMaster.Text;

            return current == _showWhenExpected;
        }
    }

    partial void OnTextChanged(string value)
    {
        Notify();

        OnPropertyChanged(nameof(HasValue));
        OnPropertyChanged(nameof(Swatch));
        OnPropertyChanged(nameof(FolderList));
        OnPropertyChanged(nameof(HasFolders));
        OnPropertyChanged(nameof(NoFolders));
        OnPropertyChanged(nameof(ClipboardHint));
        OnPropertyChanged(nameof(ShowsCredentialSummary));
        OnPropertyChanged(nameof(ShowsCredentialBox));
    }

    partial void OnShowCredentialChanged(bool value)
    {
        OnPropertyChanged(nameof(EyeHint));
        OnPropertyChanged(nameof(ShowsCredentialSummary));
        OnPropertyChanged(nameof(ShowsCredentialBox));
    }

    partial void OnFlagChanged(bool value) => Notify();

    partial void OnChoiceChanged(string value) => Notify();

    /// <summary>眼睛：收起/展开明文。</summary>
    [RelayCommand]
    private void ToggleCredential() => ShowCredential = !ShowCredential;

    /// <summary>有内容就复制走，没内容就把剪贴板粘进来。</summary>
    [RelayCommand]
    private void ClipboardAction()
    {
        if (HasValue)
        {
            try { Clipboard.SetText(Text); } catch { /* 剪贴板被别的程序占着，这次复制不了 */ }

            return;
        }

        var pasted = Clipboard.GetText().Trim();
        if (pasted.Length == 0) return;

        Text = pasted;
    }

    private void Notify()
    {
        if (_loading) return;

        // 统一按字符串存，插件那边只认字符串。
        _changed(IsText ? Text : IsFlag ? (Flag ? "1" : "0") : Choice);
    }
}

/// <summary>
/// 设置页里的一组设置项，就是一个可折叠的抽屉。
/// 插件没声明组名的项归到没有标题的那一组，始终平铺，不折叠。
/// </summary>
public sealed partial class PluginSettingsSection : ObservableObject
{
    public PluginSettingsSection(string? title, string? hint, IReadOnlyList<PluginSettingVm> settings)
    {
        Title = title ?? string.Empty;
        Hint = hint ?? string.Empty;
        Settings = settings;

        _isExpanded = title is null;
    }

    public string Title { get; }

    public string Hint { get; }

    public IReadOnlyList<PluginSettingVm> Settings { get; }

    public bool HasTitle => Title.Length > 0;

    [ObservableProperty] private bool _isExpanded;

    /// <summary>平铺组永远显示；抽屉组收起时就只剩标题那一行。</summary>
    public bool ShowsSettings => !HasTitle || IsExpanded;

    public bool ShowsHint => HasTitle && IsExpanded && Hint.Length > 0;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsSettings));
        OnPropertyChanged(nameof(ShowsHint));
    }
}

/// <summary>一个插件的全部设置项。在设置页左侧列出，选中后右侧展示其详情。</summary>
public sealed partial class PluginSettingsGroup : ObservableObject
{
    public PluginSettingsGroup(
        string id,
        string name,
        string version,
        IReadOnlyList<PluginSettingsSection> sections,
        PluginSettingVm? enabledGate = null,
        ILoginPlugin? login = null,
        string authorLine = "",
        string homepage = "",
        string footerText = "",
        string? termsOfUse = null,
        string? privacyPolicy = null)
    {
        Id = id;
        Name = name;
        Version = version;
        Sections = sections;
        EnabledGate = enabledGate;
        Login = login;
        AuthorLine = authorLine;
        Homepage = homepage;
        FooterText = footerText;
        TermsOfUse = termsOfUse?.Trim() ?? string.Empty;
        PrivacyPolicy = privacyPolicy?.Trim() ?? string.Empty;

        if (enabledGate is not null)
        {
            enabledGate.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(PluginSettingVm.Flag))
                    OnPropertyChanged(nameof(IsBodyActive));
            };
        }

        // 同一个插件下的折叠分组互斥展开：点开一个，其余带标题的分组自动收起。
        foreach (var section in sections)
        {
            if (!section.HasTitle) continue;
            var current = section;
            current.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(PluginSettingsSection.IsExpanded) || !current.IsExpanded) return;
                foreach (var other in Sections)
                {
                    if (other.HasTitle && !ReferenceEquals(other, current) && other.IsExpanded)
                        other.IsExpanded = false;
                }
            };
        }
    }

    public string Id { get; }
    public string Name { get; }
    public string Version { get; }
    public IReadOnlyList<PluginSettingsSection> Sections { get; }
    public PluginSettingVm? EnabledGate { get; }
    public ILoginPlugin? Login { get; }
    public string AuthorLine { get; }
    public string Homepage { get; }
    public string FooterText { get; }
    public string TermsOfUse { get; }
    public string PrivacyPolicy { get; }

    public bool HasEnabledGate => EnabledGate is not null;
    public bool IsBodyActive => EnabledGate is null || EnabledGate.Flag;
    public bool HasLogin => Login is not null;
    public bool HasBody => Sections.Count > 0;
    public bool HasAuthorLine => !string.IsNullOrWhiteSpace(AuthorLine);
    public bool HasHomepage => !string.IsNullOrWhiteSpace(Homepage);
    public bool HasFooter => !string.IsNullOrWhiteSpace(FooterText);
    public bool HasTermsOfUse => !string.IsNullOrWhiteSpace(TermsOfUse);
    public bool HasPrivacyPolicy => !string.IsNullOrWhiteSpace(PrivacyPolicy);
    public bool HasLegalLinks => HasTermsOfUse || HasPrivacyPolicy;
    public bool HasBottomArea => HasFooter || HasLegalLinks;

    [ObservableProperty] private bool _isSelected;
}
