namespace DataSys.Core.Logging;

/// <summary>
/// v2.1 B1：带编号的日志扩展。不改 ISyncLogger 接口（测试里的 4 个自定义 logger 零改动）：
/// ErrorC/WarnC 分配编号、拼上完整异常详情（类型 + 堆栈 + 内部异常链），返回编号供弹窗展示。
/// </summary>
public static class SyncLoggerExtensions
{
    public static string ErrorC(this ISyncLogger log, string message, Exception? ex = null)
        => Write(log, "E", log.Error, message, ex);

    public static string WarnC(this ISyncLogger log, string message, Exception? ex = null)
        => Write(log, "W", log.Warn, message, ex);

    private static string Write(ISyncLogger log, string prefix, Action<string> sink, string message, Exception? ex)
    {
        var code = ErrorCodes.Next(prefix);
        var text = ex is null
            ? $"[{code}] {message}"
            : $"[{code}] {message}{Environment.NewLine}{LogText.Detail(ex)}";
        sink(text);
        return code;
    }
}
