using System.Text;

namespace DataSys.Core.Logging;

/// <summary>
/// v2.1 B1：日志里的异常详情渲染。旧实现只写 ex.Message——类型、堆栈、内部异常全丢，
/// 开发者拿到日志定位不到代码。这里输出「类型全名: 消息 + 缩进后的堆栈 + 内部异常链」。
/// </summary>
public static class LogText
{
    /// <summary>开发者向的完整异常文本；null 返回空串。</summary>
    public static string Detail(Exception? ex)
    {
        if (ex is null) return "";
        var sb = new StringBuilder();
        Append(sb, ex, depth: 0);
        return sb.ToString().TrimEnd();
    }

    private static void Append(StringBuilder sb, Exception ex, int depth)
    {
        var pad = new string(' ', depth * 2);
        sb.Append(pad)
            .Append(ex.GetType().FullName ?? ex.GetType().Name)
            .Append(": ")
            .AppendLine(ex.Message);
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            foreach (var line in ex.StackTrace.Split('\n'))
                sb.Append(pad).Append("  ").AppendLine(line.Trim());
        }
        if (ex is AggregateException agg && agg.InnerExceptions.Count > 1)
        {
            foreach (var inner in agg.InnerExceptions)
                Append(sb, inner, depth + 1);
        }
        else if (ex.InnerException is { } inner)
        {
            Append(sb, inner, depth + 1);
        }
    }
}
