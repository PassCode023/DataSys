namespace DataSys.Core.Runtime;

/// <summary>
/// 上一轮受影响路径的回声抑制索引（不可变，整份替换保证线程安全）。
/// 语义：事件路径精确命中 / 事件位于受影响目录之下 / 事件是受影响路径的祖先目录，三者都算回声
/// ——复制目录时受影响的是文件，watcher 会对目录本身及其余子项发事件；删除目录时反之。
/// 判定复杂度 O(路径深度)（旧实现是对全部受影响路径做 StartsWith 线性扫描，首轮 60 万文件时
/// 每个 watcher 事件都是 O(60万)）。
/// 上限 MaxEntries：超限后不再收录（极端首轮的尾部路径可能触发一轮多余对账，可接受且自愈）。
/// </summary>
internal sealed class EchoIndex
{
    public const int MaxEntries = 200_000;

    private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _affectedAncestors = new(StringComparer.OrdinalIgnoreCase);   // 受影响路径的全部祖先目录

    private EchoIndex() { }

    public static EchoIndex From(IEnumerable<string> affectedPaths)
    {
        var idx = new EchoIndex();
        foreach (var path in affectedPaths)
        {
            if (idx._exact.Count >= MaxEntries)
                break;
            idx._exact.Add(path);
            foreach (var ancestor in AncestorsOf(path))
                idx._affectedAncestors.Add(ancestor);
        }
        return idx;
    }

    public bool IsEcho(string fullPath)
    {
        if (_exact.Contains(fullPath))
            return true;
        if (_affectedAncestors.Contains(fullPath))
            return true;   // 事件本身是受影响路径的祖先目录（目录复制/删除时 watcher 对目录发事件）
        foreach (var ancestor in AncestorsOf(fullPath))
        {
            if (_exact.Contains(ancestor))
                return true;   // 事件位于某个受影响目录之下（递归删除/目录复制时子项不在受影响清单里）
        }
        return false;
    }

    /// <summary>严格祖先目录（不含自身，到盘符根为止）。</summary>
    private static IEnumerable<string> AncestorsOf(string path)
    {
        var cur = path;
        while (true)
        {
            var cut = cur.LastIndexOfAny(['\\', '/']);
            if (cut <= 0)
                yield break;
            cur = cur[..cut];
            if (cur.Length == 2 && cur[1] == ':')
                yield break;   // 盘符根不参与：它几乎是所有路径的祖先，参与判定会误伤全盘
            yield return cur;
        }
    }
}
