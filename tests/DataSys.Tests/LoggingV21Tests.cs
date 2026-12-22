using System.Text.RegularExpressions;
using DataSys.Core.Logging;

namespace DataSys.Tests;

/// <summary>
/// v2.1 B1：日志补全——异常完整详情（类型/堆栈/内部异常链）、错误编号 E-####/W-####、
/// 带编号扩展方法不改 ISyncLogger 接口、FileSyncLogger 会话环境头（每进程每日志文件一次）。
/// </summary>
public class LoggingV21Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"datasync-logv21-{Guid.NewGuid():N}");

    private sealed class Capture : ISyncLogger
    {
        public List<string> Infos { get; } = [];
        public List<string> Warns { get; } = [];
        public List<string> Errors { get; } = [];
        public void Info(string message) => Infos.Add(message);
        public void Warn(string message) => Warns.Add(message);
        public void Error(string message) => Errors.Add(message);
    }

    private static Exception NestedException()
    {
        try
        {
            ThrowInner();
            throw new InvalidOperationException("不可达");
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void ThrowInner()
    {
        try
        {
            throw new ArgumentException("内层原因");
        }
        catch (Exception inner)
        {
            throw new InvalidOperationException("外层失败", inner);
        }
    }

    [Fact]
    public void LogText_Detail_含类型消息堆栈与缩进的内部异常链()
    {
        var detail = LogText.Detail(NestedException());

        Assert.Contains("System.InvalidOperationException: 外层失败", detail);
        Assert.Contains("System.ArgumentException: 内层原因", detail);
        Assert.Contains("at DataSys.Tests.LoggingV21Tests.ThrowInner()", detail);
        var lines = detail.Split(Environment.NewLine);
        Assert.Contains(lines, l => l.StartsWith("  System.ArgumentException: 内层原因"));   // 内层异常缩进一级
        Assert.Equal("", LogText.Detail(null));
    }

    [Fact]
    public void ErrorC与WarnC_分配进程内递増编号并附完整异常详情()
    {
        var log = new Capture();
        var ex = NestedException();

        var e1 = log.ErrorC("第一次失败", ex);
        var e2 = log.ErrorC("第二次失败");
        var w1 = log.WarnC("第一次警告", ex);

        Assert.Matches(@"^E-\d{4}$", e1);
        Assert.Matches(@"^E-\d{4}$", e2);
        Assert.Matches(@"^W-\d{4}$", w1);
        Assert.NotEqual(e1, e2);
        Assert.Equal(e1, log.Errors[0].Split(' ')[0].Trim('[', ']'));
        Assert.Contains("第一次失败", log.Errors[0]);
        Assert.Contains("System.InvalidOperationException: 外层失败", log.Errors[0]);   // 堆栈与类型进日志
        Assert.Contains("at DataSys.Tests.LoggingV21Tests.ThrowInner()", log.Errors[0]);
        Assert.Contains("System.ArgumentException: 内层原因", log.Errors[0]);
        Assert.DoesNotContain(System.Environment.NewLine, log.Errors[1]);                 // 无异常时单行
        Assert.Equal(w1, log.Warns[0].Split(' ')[0].Trim('[', ']'));
        Assert.Contains("第一次警告", log.Warns[0]);
    }

    [Fact]
    public void FileSyncLogger_会话环境头_字段齐全且同一进程同一日志文件只写一次()
    {
        var logger = new FileSyncLogger(_dir);
        logger.Info("第一条");
        logger.Info("第二条");
        var second = new FileSyncLogger(_dir);   // 同进程、同日志文件：不得再写一段环境头
        second.Info("第三条");

        var file = Assert.Single(Directory.GetFiles(_dir, "sync-*.log"));
        var text = File.ReadAllText(file);
        var lines = text.Split(Environment.NewLine);

        Assert.Equal(1, Regex.Matches(text, "会话环境").Count);
        Assert.Contains(lines, l => l.Contains("[INFO] 会话环境：DataSys v"));
        Assert.Contains(lines, l => l.StartsWith("系统："));
        Assert.Contains(lines, l => l.StartsWith(".NET："));
        Assert.Contains(lines, l => l.StartsWith("数据根："));
        Assert.Contains(lines, l => l.StartsWith("程序目录："));
        Assert.Contains(lines, l => l.StartsWith("命令行："));
        Assert.Contains(lines, l => l.Contains("第一条"));
        Assert.Contains(lines, l => l.Contains("第三条"));
    }

    [Fact]
    public void FileSyncLogger_错误日志带编号类型堆栈()
    {
        var logger = new FileSyncLogger(_dir);
        var code = logger.ErrorC("测试错误路径", NestedException());

        var file = Assert.Single(Directory.GetFiles(_dir, "sync-*.log"));
        var text = File.ReadAllText(file);
        Assert.Contains($"[ERROR] [{code}] 测试错误路径", text);
        Assert.Matches(@"\[ERROR\] \[E-\d{4}\]", text);
        Assert.Contains("System.InvalidOperationException: 外层失败", text);
        Assert.Contains("at DataSys.Tests.LoggingV21Tests.ThrowInner()", text);
        Assert.Contains("System.ArgumentException: 内层原因", text);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
