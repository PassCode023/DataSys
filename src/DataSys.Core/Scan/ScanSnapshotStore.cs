using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Core.Scan;

/// <summary>一次增量扫描的产出：与全量扫描同构的条目字典 + 本轮实际重扫/目录总数（展示用）
/// + 范围信息（重扫目录与其下的全部条目，供增量比对只裁决变动范围，v2.0.0 S3 阶段二）。</summary>
public sealed record IncrementalScanResult(
    Dictionary<string, FileEntry> Entries,
    int RescannedDirs,
    int TotalDirs,
    IReadOnlyList<string> ScopeDirs,
    Dictionary<string, FileEntry> ScopedEntries);

/// <summary>
/// 增量扫描的每侧快照与脏目录（v2.0.0 S3 阶段一）：通道之间常驻。事件触发的通道只重扫脏目录，
/// 全量（启动首轮/周期对账/手动/回退）完成后发布完整快照。
/// 正确性判据：同一磁盘状态下，增量产出与 TreeScanner.Scan 全量产出逐条目一致（等价性测试锁定）。
/// 标脏规则：条目变动 → 其父目录脏；目录在快照中不存在（新建/改名进入）→ 重扫时按新子树整棵纳入；
/// 目录消失 → 子树整棵移出；读不出来的目录保持脏（本轮按「未知」保护，下一轮事件再试）。
/// 线程模型：标脏来自监听事件线程（多线程），扫描/发布在通道线程——内部单锁保护，
/// 扫描期间不持锁（新事件的标脏在提交时原样保留）。
/// </summary>
public sealed class ScanSnapshotStore
{
    /// <summary>回退全量的脏目录数上限：超过 max(200, 目录总数/10) 时增量已不划算，整树重扫（纯函数，测试锁定）。</summary>
    internal static bool TooManyDirtyDirs(int dirtyCount, int totalDirs)
        => dirtyCount > Math.Max(200, totalDirs / 10);

    private sealed class Side
    {
        public bool Loaded;   // 是否发布过快照（空树≠无快照）
        public Dictionary<string, FileEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Dirty = new(StringComparer.OrdinalIgnoreCase);   // 相对目录（"" = 根目录本身）
        public bool RootDirty;   // 监听出错/重挂：事件可能整段丢失，快照不可信 → 回退全量
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Side> _sides = new(StringComparer.OrdinalIgnoreCase);

    private Side SideOf(string root)
    {
        if (!_sides.TryGetValue(root, out var side))
            _sides[root] = side = new Side();
        return side;
    }

    /// <summary>全量扫描完成后发布快照（覆盖旧快照，清空脏目录）。</summary>
    public void PublishFull(string root, IReadOnlyDictionary<string, FileEntry> fullScan)
    {
        lock (_gate)
        {
            var side = SideOf(root);
            side.Entries = new Dictionary<string, FileEntry>(fullScan, StringComparer.OrdinalIgnoreCase);
            side.Dirty.Clear();
            side.RootDirty = false;
            side.Loaded = true;
        }
    }

    /// <summary>丢弃一侧快照（通道失败/取消/根不可达后：下一次事件通道回退全量重建）。</summary>
    public void Reset(string root)
    {
        lock (_gate)
        {
            _sides.Remove(root);
        }
    }

    /// <summary>把整个根标脏（监听出错/重挂后：下一轮事件通道回退全量）。与「根目录作为普通脏目录」
    /// 是两回事——后者只重扫根这一层（含新子树），仍走增量。</summary>
    public void MarkAllDirty(string root)
    {
        lock (_gate)
        {
            SideOf(root).RootDirty = true;
        }
    }

    /// <summary>按事件条目的完整路径标脏：其父目录进入重扫集合。</summary>
    public void MarkDirtyByFullPath(string root, string fullPath)
    {
        lock (_gate)
        {
            var side = SideOf(root);
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return;   // 根外的路径（不应发生）：忽略
            var rel = fullPath[root.Length..].TrimStart(Path.DirectorySeparatorChar);
            if (rel.Length == 0)
            {
                side.Dirty.Add("");   // 根自己变动：回退全量
                return;
            }
            var cut = rel.LastIndexOf(Path.DirectorySeparatorChar);
            var parentDir = cut > 0 ? rel[..cut].Replace(Path.DirectorySeparatorChar, '/') : "";
            side.Dirty.Add(parentDir);
        }
    }

    /// <summary>
    /// 尝试增量产出该侧条目字典。返回 null = 回退全量（无快照 / 根脏 / 脏目录过多）；
    /// 成功时产出与全量同构的字典并提交快照。读不出来的目录经 reportUnreadable 上报
    /// （与全量扫描同一入口），其子树保持脏，本轮由通道按「未知」保护。
    /// </summary>
    public IncrementalScanResult? TryScanSide(string root, ExcludeMatcher filter,
        CancellationToken cancel, Action<string, Exception>? reportUnreadable)
    {
        List<string> dirty;
        Dictionary<string, FileEntry> old;
        lock (_gate)
        {
            if (!_sides.TryGetValue(root, out var side) || !side.Loaded)
                return null;   // 无快照（启动首轮）：回退全量（Loaded 与条目数无关：空树也是有效快照）
            if (side.RootDirty)
                return null;   // 监听出错后快照不可信：回退全量
            old = side.Entries;
            dirty = [.. side.Dirty];
        }

        var totalDirs = old.Values.Count(e => e.IsDir);
        if (TooManyDirtyDirs(dirty.Count, totalDirs))
            return null;   // 脏面过大：整树重扫更划算

        var newEntries = new Dictionary<string, FileEntry>(old, StringComparer.OrdinalIgnoreCase);
        var unreadableNow = new List<string>();   // 本轮读不出来的目录（保持脏 + 上报）
        var rescanned = 0;
        var scopeDirs = new List<string>();       // 本轮实际重扫的目录（含已消失的）＝比对范围
        var scopedEntries = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);

        // 由浅到深重扫：父子同脏时父目录的重扫已覆盖子目录（新子树整棵纳入），子目录再扫一遍幂等
        foreach (var dir in dirty.OrderBy(d => CountSlashes(d)))
        {
            cancel.ThrowIfCancellationRequested();
            // 目录被排除（或其祖先被排除）：整个子树本就不在快照里，保持不在——
            // 绝不能从目录内部开始扫（排除前缀检查不到，内容会被错误收录）
            if (dir.Length > 0 && (filter.IsExcluded(dir) || ExcludedByAncestor(filter, dir)))
            {
                newEntries.Remove(dir);
                RemoveSubtree(newEntries, dir);
                rescanned++;
                continue;
            }
            var abs = dir.Length == 0 ? root : Path.Combine(root, dir.Replace('/', Path.DirectorySeparatorChar));

            if (!Directory.Exists(abs))
            {
                // 目录已消失：它的条目与全部后代移出快照（改名走的是「旧父目录脏」路径，旧名在这里清掉）
                if (dir.Length > 0)
                    newEntries.Remove(dir);
                RemoveSubtree(newEntries, dir);
                rescanned++;
                continue;
            }

            List<string> sideUnreadable = [];
            Dictionary<string, FileEntry> subtree;
            try
            {
                subtree = TreeScanner.ScanSubtree(abs, dir, filter, cancel: cancel,
                    onUnreadable: (rel, ex) =>
                    {
                        sideUnreadable.Add(rel);
                        reportUnreadable?.Invoke(rel, ex);
                    });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
                                       or DirectoryNotFoundException)
            {
                // 子树根读不了/盘疑似断开：保守起见整轮回退全量（全量的熔断与完整性复核更完备）
                reportUnreadable?.Invoke(dir, ex);
                return null;
            }

            // 先移除该目录的旧快照子树，再并入重扫结果（新增/更新/删除一次到位）。
            // 目录条目本身要补回：ScanSubtree 只产出子树内容、不含目录自身（与全量扫描同构——
            // 全量里目录条目来自其父目录的枚举，重扫没有父目录视角）
            if (dir.Length > 0)
                newEntries[dir] = new FileEntry(dir, 0, Directory.GetLastWriteTimeUtc(abs), IsDir: true);
            RemoveSubtree(newEntries, dir);
            foreach (var kv in subtree)
                newEntries[kv.Key] = kv.Value;
            rescanned++;
            scopeDirs.Add(dir);
            unreadableNow.AddRange(sideUnreadable);
        }

        lock (_gate)
        {
            var side = _sides.TryGetValue(root, out var s) ? s : _sides[root] = new Side();
            side.Entries = newEntries;
            foreach (var ok in dirty)
                side.Dirty.Remove(ok);
            foreach (var u in unreadableNow)
                side.Dirty.Add(u);   // 读不出来的目录保持脏：下一轮事件通道再试（本轮按未知保护）
            // 范围条目：重扫目录之下的全部条目（快照其余部分本轮未变，不参与比对）
            foreach (var kv in newEntries)
                if (IStateStore.UnderAnyDir(kv.Key, scopeDirs))
                    scopedEntries[kv.Key] = kv.Value;
            return new IncrementalScanResult(newEntries, rescanned, totalDirs, scopeDirs, scopedEntries);
        }
    }

    /// <summary>dirRel 的某个祖先目录是否被排除（排除是子树级的：祖先被排除时本目录不在快照，也不许扫）。</summary>
    private static bool ExcludedByAncestor(ExcludeMatcher filter, string dirRel)
    {
        var cut = dirRel.LastIndexOf('/');
        while (cut > 0)
        {
            var ancestor = dirRel[..cut];
            if (filter.IsExcluded(ancestor)) return true;
            cut = ancestor.LastIndexOf('/');
        }
        return false;
    }

    /// <summary>测试诊断：一侧当前脏目录的快照（生产代码不用）。</summary>
    internal HashSet<string> DirtyForTest(string root)
    {
        lock (_gate)
        {
            return [.. _sides.TryGetValue(root, out var s) ? s.Dirty : []];
        }
    }

    /// <summary>移除 dirRel 及其全部后代（前缀规则，键比较与字典一致）。</summary>
    private static void RemoveSubtree(Dictionary<string, FileEntry> entries, string dirRel)
    {
        if (dirRel.Length == 0)
        {
            entries.Clear();
            return;
        }
        var prefix = dirRel + "/";
        foreach (var k in entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            entries.Remove(k);
    }

    private static int CountSlashes(string relPath)
    {
        var n = 0;
        foreach (var c in relPath)
            if (c == '/') n++;
        return n;
    }
}
