namespace DimensionalRadio.Core;

/// <summary>
/// 极简文件日志。日志写失败不抛异常 —— 记录日志本身不该把程序搞崩。
/// </summary>
public static class RadioLog
{
    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? exception = null) => Write("WARN", message, exception);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        if (exception is not null) line += $" | {exception.GetType().Name}: {exception.Message}";

        try
        {
            AppPaths.EnsureCreated();
            File.AppendAllText(Path.Combine(AppPaths.LogDirectory, $"radio-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
        }
        catch
        {
            // 磁盘满、目录被占用之类，放弃写文件，调用的地方该干嘛干嘛。
        }
    }
}
