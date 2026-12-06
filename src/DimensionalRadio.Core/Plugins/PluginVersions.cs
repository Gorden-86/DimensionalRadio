using System.Diagnostics.CodeAnalysis;

namespace DimensionalRadio.Core.Plugins;

/// <summary>
/// 比版本号。只管一件事：清单里的版本是不是比本地这个新。
/// 本地版本读不到（插件没加载起来、被拒、或者文件是手放的）就当有更新，让用户能重装一次。
/// </summary>
public static class PluginVersions
{
    public static bool IsNewer(string candidate, string? installed)
    {
        if (string.IsNullOrWhiteSpace(installed)) return true;

        // 解析不了的就别装懂，按有更新处理。
        if (!TryParse(candidate, out var wanted) || !TryParse(installed, out var current)) return true;

        return wanted > current;
    }

    /// <summary>去掉 -beta / +build 这种尾巴，只拿数字段比。</summary>
    private static bool TryParse(string text, [NotNullWhen(true)] out Version? version)
    {
        var core = text.Split('-', '+')[0].Trim();
        if (!core.Contains('.')) core += ".0";

        return Version.TryParse(core, out version);
    }
}
