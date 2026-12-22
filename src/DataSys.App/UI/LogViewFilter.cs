namespace DataSys.App.UI;

/// <summary>v2.1 B4：日志查看器的级别过滤选项。</summary>
internal enum LogLevelFilter
{
    All,
    WarnAndError,
    ErrorOnly,
}

/// <summary>v2.1 B4：日志窗口的过滤/搜索/截断纯函数（测试锁定）。
/// 级别按日志行里的 `[ERROR]` / `[WARN]` 标记识别；搜索大小写不敏感；超长时保留最近 5000 行。</summary>
internal static class LogViewFilter
{
    public const int MaxDisplayLines = 5000;

    public static bool Matches(string line, LogLevelFilter level, string? search)
    {
        var isError = line.Contains("[ERROR]", StringComparison.Ordinal);
        var isWarn = line.Contains("[WARN]", StringComparison.Ordinal);
        var levelOk = level switch
        {
            LogLevelFilter.ErrorOnly => isError,
            LogLevelFilter.WarnAndError => isError || isWarn,
            _ => true,
        };
        if (!levelOk) return false;
        var query = (search ?? "").Trim();
        return query.Length == 0 || line.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>过滤后取尾部最多 <see cref="MaxDisplayLines"/> 行；Truncated=true 表示头部有内容被截掉。</summary>
    public static (IReadOnlyList<string> Lines, bool Truncated) Apply(
        IReadOnlyList<string> lines, LogLevelFilter level, string? search)
    {
        var filtered = lines.Where(l => Matches(l, level, search)).ToList();
        var truncated = filtered.Count > MaxDisplayLines;
        if (truncated)
            filtered = filtered.Skip(filtered.Count - MaxDisplayLines).ToList();
        return (filtered, truncated);
    }
}
