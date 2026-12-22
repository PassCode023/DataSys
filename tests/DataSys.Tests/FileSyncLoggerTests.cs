using DataSys.Core.Logging;

namespace DataSys.Tests;

public class FileSyncLoggerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"datasync-log-{Guid.NewGuid():N}");

    [Fact]
    public void 日志按天分文件写入且带时间戳()
    {
        var logger = new FileSyncLogger(_dir);

        logger.Info("任务启动");
        logger.Warn("重试一次");

        var file = Path.Combine(_dir, $"sync-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(file));
        var lines = File.ReadAllLines(file);
        Assert.Contains(lines, l => l.Contains("INFO") && l.Contains("任务启动"));
        Assert.Contains(lines, l => l.Contains("WARN") && l.Contains("重试一次"));
    }

    // ---------- v2.0.3：日志保留策略 ----------

    [Fact]
    public void 旧日志超过保留天数被清理_未到期与当前与其他文件保留()
    {
        Directory.CreateDirectory(_dir);
        var oldLog = Path.Combine(_dir, "sync-20260101.log");
        var recentLog = Path.Combine(_dir, "sync-20260112.log");
        var unrelated = Path.Combine(_dir, "notes.txt");
        var customSync = Path.Combine(_dir, "sync-custom.log");
        File.WriteAllText(oldLog, "old");
        File.WriteAllText(recentLog, "recent");
        File.WriteAllText(unrelated, "keep");
        File.WriteAllText(customSync, "keep-custom");
        File.SetLastWriteTimeUtc(oldLog, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(recentLog, new DateTime(2026, 1, 12, 0, 0, 0, DateTimeKind.Utc));
        var now = new DateTime(2026, 1, 15, 12, 0, 0);
        var logger = new FileSyncLogger(_dir, retentionDays: 7, maxTotalBytes: 0, now: () => now);

        logger.Info("触发清理");

        Assert.False(File.Exists(oldLog), "超过 7 天的旧日志应被清理");
        Assert.True(File.Exists(recentLog), "保留期内的日志应保留");
        Assert.True(File.Exists(unrelated), "目录里的非日志文件不得碰");
        Assert.True(File.Exists(customSync), "非 sync-yyyyMMdd.log 命名的文件不得碰");
        Assert.True(File.Exists(Path.Combine(_dir, "sync-20260115.log")), "当前日志保留");
    }

    [Fact]
    public void 总量超上限_从最旧开始删_只剩当前日志也不删当前()
    {
        Directory.CreateDirectory(_dir);
        var oldest = Path.Combine(_dir, "sync-20260101.log");
        var middle = Path.Combine(_dir, "sync-20260102.log");
        File.WriteAllText(oldest, new string('a', 500));
        File.WriteAllText(middle, new string('b', 500));
        File.SetLastWriteTimeUtc(oldest, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(middle, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        var now = new DateTime(2026, 1, 15, 12, 0, 0);
        // v2.1 B1：首写会追加会话环境头，当前日志体积不固定——先用同一文件路径写一次让环境头落盘，
        // 再按「当前日志实际长度 + 900」定总量上限（两个旧文件各 500：删掉最旧的 500 后正好回到上限内）
        var seed = new FileSyncLogger(_dir, retentionDays: 0, maxTotalBytes: 0, now: () => now);
        seed.Info("初始化日志头");
        var current = Path.Combine(_dir, "sync-20260115.log");
        var currentLen = new FileInfo(current).Length;
        var logger = new FileSyncLogger(_dir, retentionDays: 0, maxTotalBytes: currentLen + 900, now: () => now);

        logger.Info("触发清理");

        Assert.False(File.Exists(oldest), "总量超限先删最旧的日志");
        Assert.True(File.Exists(middle), "删到上限以内即停，较新的日志保留");
        Assert.True(File.Exists(current));

        // 上限小于单条当前日志：其他日志清光后当前日志仍必须保留
        var tinyDir = Path.Combine(_dir, "tiny");
        Directory.CreateDirectory(tinyDir);
        var onlyOld = Path.Combine(tinyDir, "sync-20260101.log");
        File.WriteAllText(onlyOld, new string('x', 500));
        File.SetLastWriteTimeUtc(onlyOld, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var tiny = new FileSyncLogger(tinyDir, retentionDays: 0, maxTotalBytes: 1, now: () => now);

        tiny.Info("当前日志即使超上限也不能删");
        Assert.False(File.Exists(onlyOld));
        Assert.True(File.Exists(Path.Combine(tinyDir, "sync-20260115.log")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
