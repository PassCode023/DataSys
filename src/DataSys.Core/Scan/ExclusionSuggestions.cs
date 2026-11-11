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
    /// 「只同步最近 N 年」（文件夹名格式模板版）：模板中 <c>YYYY</c> 代表 4 位年份，
    /// <c>?</c> 代表任意一个字符，其余字符按字面匹配（<c>*</c> 原样透传给通配规则）。
    /// 为 [oldestYear, keepFromYear-1] 每年生成一条规则。
    /// 模板必须含 YYYY，否则抛 ArgumentException。
    /// </summary>
    public static string[] TemplateYearRules(string template, int keepFromYear, int oldestYear = 2000)
    {
        if (string.IsNullOrWhiteSpace(template) || !template.Contains("YYYY"))
            throw new ArgumentException("文件夹名格式模板必须包含 YYYY（4 位年份占位）。", nameof(template));

        var rules = new List<string>();
        for (var y = oldestYear; y < keepFromYear; y++)
            rules.Add(template.Replace("YYYY", y.ToString()));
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
