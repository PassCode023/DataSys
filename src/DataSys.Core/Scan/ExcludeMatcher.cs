using System.Text.RegularExpressions;

namespace DataSys.Core.Scan;

/// <summary>
/// 排除规则匹配器。
/// 模式含 '/' 时对整个相对路径做通配匹配（'*' 可跨越分隔符，用于排除子树，如 "build/*"）；
/// 不含 '/' 时对名字做通配匹配（如 "*.tmp"、"thumbs.db"）：命中同名文件排除该文件，
/// 命中同名文件夹则整个子树一并排除（扫描器对被命中的目录不再递归，v1.7.4 起）。
/// 匹配一律大小写不敏感。
/// </summary>
public sealed partial class ExcludeMatcher
{
    public static ExcludeMatcher None { get; } = new([]);

    private readonly (bool MatchFullPath, Regex Pattern)[] _rules;

    public ExcludeMatcher(IEnumerable<string> patterns)
        => _rules = patterns.Select(Compile).ToArray();

    public bool IsExcluded(string relPath)
    {
        var fileName = relPath.Contains('/') ? relPath[(relPath.LastIndexOf('/') + 1)..] : relPath;
        foreach (var (matchFullPath, pattern) in _rules)
        {
            if (pattern.IsMatch(matchFullPath ? relPath : fileName))
                return true;
        }
        return false;
    }

    private static (bool, Regex) Compile(string pattern)
    {
        bool fullPath = pattern.Contains('/');
        var regex = new Regex("^" + Regex.Escape(pattern).Replace("""\*""", ".*").Replace("""\?""", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return (fullPath, regex);
    }
}
