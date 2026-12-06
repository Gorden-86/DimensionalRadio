namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 轻量级播放补充读取日志：读取失败只代表本次无增强数据，记一条日志即可，不影响基础播放状态。
/// </summary>
internal static class MediaReadDiagnostics
{
    internal static void Info(string source, string message) => RadioLog.Info($"[{source}] {message}");

    internal static void Report(string source, string stage, string message, int processId, string processName) =>
        RadioLog.Warn($"[{source}] {stage}: {message} (pid={processId} {processName})");

    internal static void Report(string source, string stage, string message, int processId, string processName, Exception exception) =>
        RadioLog.Warn($"[{source}] {stage}: {message} (pid={processId} {processName})", exception);
}
