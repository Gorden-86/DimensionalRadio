using Microsoft.Win32;

namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 开机自启动。就往 HKCU 的 Run 里放一条本程序路径，开关成不成立看这条在不在。
/// 不存进 settings.json —— 系统里登记了什么才是真的。
/// </summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DimensionalRadio";

    /// <summary>登记的是当前这个 exe 才算开着；换了目录还留着旧路径就当没开。</summary>
    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);

        if (key?.GetValue(ValueName) is not string value) return false;

        var path = Environment.ProcessPath;

        return path is not null && string.Equals(value.Trim('"'), path, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key is null) return;

        if (!enabled)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        var path = Environment.ProcessPath;
        if (path is null) return;

        key.SetValue(ValueName, $"\"{path}\"");
    }
}
