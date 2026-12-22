namespace DataSys.Core.Logging;

/// <summary>
/// v2.1 B1：进程内错误/警告短编号（E-0001 / W-0001）。重启后计数重置——编号只承诺
/// 「本次会话内弹窗与日志行能对上」，跨会话定位靠日志时间戳。
/// </summary>
public static class ErrorCodes
{
    private static int _error;
    private static int _warn;

    /// <summary>下一个编号：prefix="E" → E-0001，其余（"W"）→ W-0001。</summary>
    public static string Next(string prefix)
    {
        var isWarn = string.Equals(prefix, "W", StringComparison.OrdinalIgnoreCase);
        var n = isWarn ? Interlocked.Increment(ref _warn) : Interlocked.Increment(ref _error);
        return $"{(isWarn ? "W" : "E")}-{n:D4}";
    }
}
