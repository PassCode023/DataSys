using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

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

/// <summary>按天分文件的简易文本日志：logs/sync-yyyyMMdd.log，线程安全追加写。
/// v2.0.3：日志保留策略——只保留最近 <see cref="DefaultRetentionDays"/> 天、总量不超过
/// <see cref="DefaultMaxTotalBytes"/>（清理从最旧日志开始，当前日志永不删），每小时最多检查一次；
/// 旧实现无限追加，常驻程序运行几年后日志目录无限增长。</summary>
public sealed class FileSyncLogger : ISyncLogger
{
    public const int DefaultRetentionDays = 30;
    public const long DefaultMaxTotalBytes = 200L * 1024 * 1024;   // 200 MB
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly object HeaderGate = new();
    private static readonly HashSet<string> HeaderWritten = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _logDir;
    private readonly int _retentionDays;
    private readonly long _maxTotalBytes;
    private readonly Func<DateTime> _now;
    private readonly object _lock = new();
    private DateTime _lastPruneAt = DateTime.MinValue;

    public FileSyncLogger(string logDir, int retentionDays = DefaultRetentionDays, long maxTotalBytes = DefaultMaxTotalBytes)
        : this(logDir, retentionDays, maxTotalBytes, now: null)
    {
    }

    /// <summary>时钟可注入（测试用）；生产走默认 DateTime.Now。</summary>
    internal FileSyncLogger(string logDir, int retentionDays, long maxTotalBytes, Func<DateTime>? now)
    {
        _logDir = logDir;
        _retentionDays = retentionDays;
        _maxTotalBytes = maxTotalBytes;
        _now = now ?? (() => DateTime.Now);
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        try
        {
            Directory.CreateDirectory(_logDir);
            var now = _now();
            var file = Path.Combine(_logDir, $"sync-{now:yyyyMMdd}.log");
            lock (_lock)
            {
                // v2.1 B1：每个进程首次写某天的日志时追加一段环境头（换机排查有据可依）
                if (MarkHeaderPending(file))
                    File.AppendAllText(file, BuildEnvironmentHeader(now) + Environment.NewLine);
                File.AppendAllText(file, $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
                if (_lastPruneAt == DateTime.MinValue || now - _lastPruneAt >= PruneInterval)
                {
                    _lastPruneAt = now;
                    Prune(now, file);
                }
            }
        }
        catch
        {
            // 日志失败绝不能影响同步主流程
        }
    }

    /// <summary>按「保留天数 + 总量上限」清理按天日志：只认 sync-yyyyMMdd.log；当前日志永不删；
    /// 任何清理失败吞掉（日志目录被占用等不能影响同步主流程）。</summary>
    private void Prune(DateTime nowLocal, string currentFile)
    {
        try
        {
            if (!Directory.Exists(_logDir)) return;
            var current = Path.GetFullPath(currentFile);
            var files = Directory.GetFiles(_logDir, "sync-*.log")
                .Where(IsDailyLogFile)
                .Where(p => !string.Equals(Path.GetFullPath(p), current, StringComparison.OrdinalIgnoreCase))
                .Select(p => new FileInfo(p))
                .Where(fi => fi.Exists)
                .ToList();

            if (_retentionDays > 0)
            {
                var cutoffUtc = nowLocal.AddDays(-_retentionDays).ToUniversalTime();
                foreach (var fi in files.Where(f => f.LastWriteTimeUtc < cutoffUtc).ToList())
                {
                    try
                    {
                        File.Delete(fi.FullName);
                        files.Remove(fi);
                    }
                    catch
                    {
                        // 被占用/无权限：跳过，下次清理再试
                    }
                }
            }

            if (_maxTotalBytes > 0)
            {
                long total = (File.Exists(current) ? new FileInfo(current).Length : 0) + files.Sum(f => f.Length);
                foreach (var fi in files.OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal).ToList())
                {
                    if (total <= _maxTotalBytes) break;
                    try
                    {
                        var len = fi.Length;
                        File.Delete(fi.FullName);
                        total -= len;
                    }
                    catch
                    {
                        // 删不掉就继续试更旧的
                    }
                }
            }
        }
        catch
        {
            // 清理失败不影响日志写入与同步
        }
    }

    private static bool IsDailyLogFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length == 17
               && name.StartsWith("sync-", StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MarkHeaderPending(string file)
    {
        var full = Path.GetFullPath(file);
        lock (HeaderGate) return HeaderWritten.Add(full);
    }

    /// <summary>会话环境头：进程版本、系统、.NET、数据根、程序目录、完整命令行（每进程每日志文件一次）。</summary>
    private string BuildEnvironmentHeader(DateTime nowLocal)
    {
        var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_logDir)) ?? _logDir;
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"[INFO] 会话环境：DataSys v{EntryVersion()}");
        sb.AppendLine($"时间：{nowLocal:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"系统：{RuntimeInformation.OSDescription}（{Environment.OSVersion.VersionString}）");
        sb.AppendLine($".NET：{Environment.Version}");
        sb.AppendLine($"数据根：{dataRoot}");
        sb.AppendLine($"程序目录：{AppContext.BaseDirectory}");
        sb.AppendLine($"命令行：{Environment.CommandLine}");
        sb.Append("============================================================");
        return sb.ToString();
    }

    private static string EntryVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(FileSyncLogger).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info)) return info.Trim();
            return asm.GetName().Version?.ToString(3) ?? "未知";
        }
        catch
        {
            return "未知";
        }
    }
}
