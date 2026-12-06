using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>一条全局快捷键定义（固定动作 id、显示名与默认按键组合）。</summary>
public sealed record HotkeyDefinition(string Id, string Label, string DefaultGesture);

/// <summary>
/// 全局快捷键管理器：用隐藏 0×0 窗口收 WM_HOTKEY，不依赖主窗口是否打开或最小化到托盘。
/// 每次在设置页修改快捷键后调用 Apply 立即生效。
/// </summary>
internal sealed class GlobalHotkeyManager : IDisposable
{
    public const string ActionTogglePanels = "togglePanels";
    public const string ActionToggleLock = "toggleLock";
    public const string ActionToggleWallpaper = "toggleWallpaper";
    public const string ActionToggleWindow = "toggleWindow";

    public static readonly IReadOnlyList<HotkeyDefinition> Definitions =
    [
        new(ActionTogglePanels, "显示 / 隐藏全部挂件", "Ctrl+Alt+H"),
        new(ActionToggleLock, "锁定 / 解锁全部挂件", "Ctrl+Alt+L"),
        new(ActionToggleWallpaper, "暂停 / 恢复壁纸", "Ctrl+Alt+P"),
        new(ActionToggleWindow, "显示 / 隐藏主窗口", "Ctrl+Alt+D")
    ];

    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private readonly HwndSource _source;
    private readonly Action<string> _dispatch;
    private readonly Dictionary<int, string> _registered = new();
    private HashSet<string> _failedIds = new(StringComparer.OrdinalIgnoreCase);

    public GlobalHotkeyManager(Action<string> dispatch)
    {
        _dispatch = dispatch;
        _source = new HwndSource(new HwndSourceParameters("DimensionalRadioHotkeys")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        });
        _source.AddHook(OnMessage);
    }

    public IReadOnlySet<string> FailedIds => _failedIds;

    /// <summary>按当前设置重新注册全部全局热键；总开关关闭时释放全部热键。</summary>
    public IReadOnlySet<string> Apply(bool enabled, IReadOnlyDictionary<string, string> configured)
    {
        UnregisterAll();
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!enabled)
        {
            _failedIds = failed;
            return failed;
        }

        var idCounter = 100;
        foreach (var def in Definitions)
        {
            var gesture = configured.TryGetValue(def.Id, out var stored) ? stored : def.DefaultGesture;
            if (string.IsNullOrWhiteSpace(gesture)) continue;

            if (!TryParseGesture(gesture, out var mod, out var vk))
            {
                failed.Add(def.Id);
                continue;
            }

            var atomId = ++idCounter;
            if (RegisterHotKey(_source.Handle, atomId, mod | ModNoRepeat, vk))
            {
                _registered[atomId] = def.Id;
            }
            else
            {
                failed.Add(def.Id);
                RadioLog.Warn($"全局快捷键注册失败（可能被其他程序占用）：{def.Label} = {gesture}");
            }
        }

        _failedIds = failed;
        return failed;
    }

    private void UnregisterAll()
    {
        foreach (var atomId in _registered.Keys)
            UnregisterHotKey(_source.Handle, atomId);
        _registered.Clear();
    }

    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotkey) return IntPtr.Zero;

        var atomId = wParam.ToInt32();
        if (_registered.TryGetValue(atomId, out var actionId))
        {
            handled = true;
            _dispatch(actionId);
        }

        return IntPtr.Zero;
    }

    /// <summary>把 WPF 捕获的修饰键 + 主键格式化成统一字符串（如 Ctrl+Alt+H）。</summary>
    public static string? FormatGesture(ModifierKeys modifiers, Key key)
    {
        if (key == Key.System) return null;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)
            return null;

        // 全局热键必须带修饰键，避免把单字母键劫持掉导致无法打字（F1~F12 除外）。
        var isFunctionKey = key is >= Key.F1 and <= Key.F12;
        if (modifiers == ModifierKeys.None && !isFunctionKey) return null;

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

        parts.Add(FormatKeyName(key));
        return string.Join('+', parts);
    }

    public static bool TryParseGesture(string gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(gesture)) return false;

        var tokens = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;

        Key? mainKey = null;
        foreach (var token in tokens)
        {
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
                modifiers |= ModControl;
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                modifiers |= ModAlt;
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                modifiers |= ModShift;
            else if (token.Equals("Win", StringComparison.OrdinalIgnoreCase))
                modifiers |= ModWin;
            else if (TryParseKeyName(token, out var parsed))
                mainKey = parsed;
            else
                return false;
        }

        if (mainKey is null) return false;
        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(mainKey.Value);
        return virtualKey != 0;
    }

    private static string FormatKeyName(Key key)
    {
        if (key is >= Key.D0 and <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
        return key.ToString();
    }

    private static bool TryParseKeyName(string token, out Key key)
    {
        if (token.Length == 1 && char.IsDigit(token[0]))
        {
            key = Key.D0 + (token[0] - '0');
            return true;
        }

        return Enum.TryParse(token, ignoreCase: true, out key);
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.RemoveHook(OnMessage);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
