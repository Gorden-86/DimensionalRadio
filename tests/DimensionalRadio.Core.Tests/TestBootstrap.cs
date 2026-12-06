using System.Runtime.CompilerServices;

namespace DimensionalRadio.Core.Tests;

/// <summary>
/// 测试跑之前把数据根目录指到临时位置：不碰用户真实的曲库，也不往真实日志里写字。
/// 必须在任何代码访问 AppPaths 之前执行，所以用 ModuleInitializer。
/// </summary>
internal static class TestBootstrap
{
    [ModuleInitializer]
    internal static void RedirectAppData()
    {
        Environment.SetEnvironmentVariable(
            "DIMENSIONAL_RADIO_HOME",
            Path.Combine(Path.GetTempPath(), "dimensional-radio-tests"));
    }
}
