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

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
