namespace DataSys.Core.Runtime;

/// <summary>
/// 上一轮受影响路径的回声抑制索引（不可变，整份替换保证线程安全）。
/// 语义：事件路径精确命中 / 事件位于受影响目录之下 / 事件是受影响路径的祖先目录，三者都算「疑似回声」
/// ——复制目录时受影响的是文件，watcher 会对目录本身及其余子项发事件；删除目录时反之。
/// 疑似命中后调用方再用 <see cref="AffectedWrite"/> 的期望元数据核实磁盘现状
/// （v1.7.4：只按路径吞会把用户对「刚同步文件」的修改/删除无限吞掉）。
/// 判定复杂度 O(路径深度)（旧实现是对全部受影响路径做 StartsWith 线性扫描，首轮 60 万文件时
/// 每个 watcher 事件都是 O(60万)）。
/// 上限 MaxEntries：超限后不再收录（极端首轮的尾部路径可能触发一轮多余对账，可接受且自愈）。
/// </summary>
internal sealed class EchoIndex
{
    public const int MaxEntries = 200_000;

    private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _affectedAncestors = new(StringComparer.OrdinalIgnoreCase);   // 受影响路径的全部祖先目录
    private readonly Dictionary<string, Exec.AffectedWrite> _writes = new(StringComparer.OrdinalIgnoreCase);

    private EchoIndex() { }

    public static EchoIndex From(IEnumerable<Exec.AffectedWrite> writes)
    {
        var idx = new EchoIndex();
        foreach (var w in writes)
        {
            if (idx._exact.Count >= MaxEntries)
                break;
            // 分隔符统一规范化成反斜杠：任务根含正斜杠（手写 tasks.json）时 FullPath 产物与
            // FSW 事件路径的写法不一致，不规范化则字符串比对全部落空、回声抑制整轮失效（v1.7.5）
            var path = w.Path.Replace('/', Path.DirectorySeparatorChar);
            idx._exact.Add(path);
            idx._writes[path] = w with { Path = path };
            foreach (var ancestor in AncestorsOf(path))
                idx._affectedAncestors.Add(ancestor);
        }
        return idx;
    }

    /// <summary>只记路径、不核元数据的旧语义构造（测试/回退用）。</summary>
    public static EchoIndex FromPaths(IEnumerable<string> paths)
        => From(paths.Select(Exec.AffectedWrite.PathOnly));

    /// <summary>路径是否落在上一轮受影响路径集合内（疑似自身写入的回声）。</summary>
    public bool MightBeEcho(string fullPath)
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

    /// <summary>取引擎当初写入该路径时的期望元数据（仅精确命中时有）。</summary>
    public bool TryGetWrite(string fullPath, out Exec.AffectedWrite write)
        => _writes.TryGetValue(fullPath, out write!);

    /// <summary>事件路径是否位于本轮引擎删除的路径之下（其尾随事件一律按回声，不存在用户改动）。
    /// 只认「某个祖先本身就是精确记录的已删路径」：不能按「已删路径的祖先」反着标——那样会把任务根
    /// 目录标进去，吞掉整个任务下的所有事件（v1.7.4 首版实测踩坑）。</summary>
    public bool UnderDeletedSubtree(string fullPath)
    {
        foreach (var ancestor in AncestorsOf(fullPath))
        {
            if (_writes.TryGetValue(ancestor, out var w) && !w.ExpectsExist)
                return true;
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
