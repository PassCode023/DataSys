using System.Text;

namespace DataSys.App.UI;

/// <summary>
/// 网格单元格的折行辅助（v1.7.5）：DataGridView 单元格开了自动换行，也只在空格与汉字之间折行——
/// 路径这类没有空格的长串不会在中间断开，直接被列边缘切掉（结果明细截图复核实测）；
/// 布局门禁的截断扫描是按「长串会断」来量的，量不出来。这里给放不进列宽的长串按实际渲染宽度插入空格
/// 作为折行点：内容一字不少，只是多了几个空格；行高自适应读的就是这份显示文本，行随之变高。
/// </summary>
internal static class GridText
{
    /// <summary>单元格左右内边距的余量（像素）：宁可多折一次，不可被切掉。</summary>
    private const int CellPaddingPx = 8;

    /// <summary>把文本里放不进列宽的「折不动」长串按列宽插入空格折行点。短文本原样返回。</summary>
    internal static string BreakLongRuns(string? text, int columnWidthPx, Font font)
    {
        if (string.IsNullOrEmpty(text) || columnWidthPx <= 0) return text ?? "";
        var available = columnWidthPx - CellPaddingPx;
        var sb = new StringBuilder(text.Length + 16);
        var i = 0;
        while (i < text.Length)
        {
            if (IsBreakable(text[i]))
            {
                sb.Append(text[i]);
                i++;
                continue;
            }
            var end = i;
            while (end < text.Length && !IsBreakable(text[end])) end++;
            AppendRun(sb, text.AsSpan(i, end - i), available, font);
            i = end;
        }
        return sb.ToString();
    }

    /// <summary>文本里「折不动」的片段：连续的非空白、非汉字字符（汉字之间本来就能折行）。</summary>
    internal static IEnumerable<string> UnbreakableRuns(string text)
    {
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inRun = i < text.Length && !IsBreakable(text[i]);
            if (inRun && start < 0)
                start = i;
            else if (!inRun && start >= 0)
            {
                yield return text[start..i];
                start = -1;
            }
        }
    }

    /// <summary>空格与汉字（含中文标点、全角字符、日韩文字）是系统文字排版认可的折行位置。</summary>
    internal static bool IsBreakable(char c)
        => char.IsWhiteSpace(c)
           || (c >= '\u2E80' && c <= '\u9FFF')      // 部首、假名、中文标点、汉字
           || (c >= '\uAC00' && c <= '\uD7AF')      // 谚文
           || (c >= '\uF900' && c <= '\uFAFF')      // 汉字兼容区
           || (c >= '\uFF00' && c <= '\uFFEF');     // 全角字符

    private static void AppendRun(StringBuilder sb, ReadOnlySpan<char> run, int available, Font font)
    {
        if (Width(run, font) <= available)
        {
            sb.Append(run);
            return;
        }
        // 优先在路径分隔符后面折（一段一段地换行，读起来还是一条路径）；
        // 分隔符之间还放不下的（超长文件名）再按实际渲染宽度硬折
        var remaining = run;
        var first = true;
        while (remaining.Length > 0)
        {
            var separator = remaining.IndexOf('\\');
            var segment = separator < 0 ? remaining : remaining[..(separator + 1)];
            while (segment.Length > 0)
            {
                var take = Math.Min(segment.Length, Fit(segment, available, font));
                if (!first) sb.Append(' ');
                sb.Append(segment[..take]);
                first = false;
                segment = segment[take..];
            }
            remaining = separator < 0 ? [] : remaining[(separator + 1)..];
        }
    }

    /// <summary>从片段开头最多取多少个字符还放得进可用宽度（调用方已保证整段放不下；至少 1 个字符，保证有进展）。</summary>
    private static int Fit(ReadOnlySpan<char> span, int available, Font font)
    {
        int lo = 1, hi = span.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Width(span[..mid], font) <= available) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    private static int Width(ReadOnlySpan<char> span, Font font)
        => span.Length == 0 ? 0
            : TextRenderer.MeasureText(span.ToString(), font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
}
