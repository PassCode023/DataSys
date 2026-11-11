namespace DataSys.Core.Scan;

/// <summary>勾选器条目：相对根目录第一层的名字、是否目录、用户是否勾选（勾选=要同步）。</summary>
public sealed record PickEntry(string Name, bool IsDir, bool Checked);

/// <summary>
/// 排除规则辅助生成：把勾选器的选择翻译成通配规则，供任务编辑对话框写回排除框。
/// 目录用「名/*」（根目录限定，目录本体由扫描器空壳剪除）；
/// 文件用裸名字（注意：会在任意层级同名命中，故勾选器文件排除属少见用法）。
/// </summary>
public static class ExclusionSuggestions
{
    /// <summary>未勾选条目 → 排除规则（保持传入顺序）。</summary>
    public static string[] RulesForUnchecked(IEnumerable<PickEntry> entries)
        => entries.Where(e => !e.Checked)
            .Select(e => e.IsDir ? $"{e.Name}/*" : e.Name)
            .ToArray();

    /// <summary>
    /// 「只同步最近 N 年」：为 [oldestYear, keepFromYear-1] 每年生成一条排除规则。
    /// 时间戳样式（202109110844）→ "年????????"；年份样式（2021）→ "年"。
    /// </summary>
    public static string[] YearRangeRules(int keepFromYear, bool timestampFolders, int oldestYear = 2000)
    {
        var rules = new List<string>();
        for (var y = oldestYear; y < keepFromYear; y++)
            rules.Add(timestampFolders ? $"{y}????????" : y.ToString());
        return [.. rules];
    }

    /// <summary>追加新规则到现有列表：忽略重复（大小写不敏感），原有规则保持在前面。</summary>
    public static string[] AppendUnique(IEnumerable<string> existing, IEnumerable<string> additions)
    {
        var result = existing.ToList();
        var seen = new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
        foreach (var rule in additions)
        {
            if (seen.Add(rule))
                result.Add(rule);
        }
        return [.. result];
    }
}
