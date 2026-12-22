namespace DataSys.Core.Logging;

public interface ISyncLogger
{
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>不记录任何内容的空日志（未注入日志时的默认实现）。</summary>
internal sealed class NullSyncLogger : ISyncLogger
{
    public static readonly NullSyncLogger Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
}

/// <summary>按天分文件的简易文本日志：logs/sync-yyyyMMdd.log，线程安全追加写。</summary>
public sealed class FileSyncLogger(string logDir) : ISyncLogger
{
    private readonly object _lock = new();

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            var file = Path.Combine(logDir, $"sync-{DateTime.Now:yyyyMMdd}.log");
            lock (_lock)
            {
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志失败绝不能影响同步主流程
        }
    }
}
