namespace CDriveMigrator.Core.Logging;

public enum LogLevel { Info, Warning, Error }

public interface ILog
{
    void Write(LogLevel level, string message);
}

public static class LogExtensions
{
    public static void Info(this ILog log, string msg) => log.Write(LogLevel.Info, msg);
    public static void Warn(this ILog log, string msg) => log.Write(LogLevel.Warning, msg);
    public static void Error(this ILog log, string msg) => log.Write(LogLevel.Error, msg);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Write(LogLevel level, string message) { }
}

/// <summary>追加写入 UTF-8 文本日志（线程安全）。每行：本地时间 [级别] 消息。</summary>
public sealed class FileLog : ILog
{
    private readonly string _path;
    private readonly object _gate = new();

    public FileLog(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    public string FilePath => _path;

    public void Write(LogLevel level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
        lock (_gate)
        {
            File.AppendAllText(_path, line, System.Text.Encoding.UTF8);
        }
    }
}

public sealed class CompositeLog(params ILog[] logs) : ILog
{
    public void Write(LogLevel level, string message)
    {
        foreach (var l in logs) l.Write(level, message);
    }
}

public sealed class MemoryLog : ILog
{
    private readonly List<(LogLevel, string)> _lines = new();
    public IReadOnlyList<(LogLevel Level, string Message)> Lines { get { lock (_lines) return _lines.ToList(); } }
    public void Write(LogLevel level, string message) { lock (_lines) _lines.Add((level, message)); }
}
