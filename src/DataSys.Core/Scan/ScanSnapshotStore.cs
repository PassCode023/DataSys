using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Core.Scan;

/// <summary>一次增量扫描的产出：与全量扫描同构的条目字典 + 本轮实际重扫/目录总数（展示用）
/// + 重扫目录清单（两侧取并集 = 比对范围，v2.0.0 S3 阶段二）。</summary>
public sealed record IncrementalScanResult(
    Dictionary<string, FileEntry> Entries,
    int RescannedDirs,
    int TotalDirs,
    IReadOnlyList<string> ScopeDirs);

/// <summary>
/// 增量扫描的每侧快照与脏目录（v2.0.0 S3 阶段一）：通道之间常驻。事件触发的通道只重扫脏目录，
/// 全量（启动首轮/周期对账/手动/回退）完成后发布完整快照。
/// 正确性判据：同一磁盘状态下，增量产出与 TreeScanner.Scan 全量产出逐条目一致（等价性测试锁定）。
/// 标脏规则：条目变动 → 其父目录脏；目录在快照中不存在（新建/改名进入）→ 重扫时按新子树整棵纳入；
/// 目录消失 → 子树整棵移出；读不出来的目录上报后保持脏、旧条目留在快照里（本轮由通道按「未知」保护）。
/// 线程模型：标脏来自监听事件线程（多线程），扫描/发布在通道线程——内部单锁保护，
/// 扫描期间不持锁（新事件的标脏在提交时原样保留）。
/// </summary>
public sealed class ScanSnapshotStore
{
    /// <summary>回退全量的脏目录数上限：超过 max(200, 目录总数/10) 时增量已不划算，整树重扫（纯函数，测试锁定）。</summary>
    internal static bool TooManyDirtyDirs(int dirtyCount, int totalDirs)
        => dirtyCount > Math.Max(200, totalDirs / 10);

    /// <summary>一侧快照：条目字典 + 「父目录 → 直接子条目」索引 + 目录条目数，三者同帧维护。
    /// 索引的作用：重扫时移除一个目录的旧子树、按比对范围裁剪条目，都只触碰范围内的条目。
    /// 没有它只能整表遍历——20 万条目的快照整表走一遍约 20ms（键字符串散落在堆上，事件驱动下缓存是冷的），
    /// 增量通道里有三处这样的遍历时，「只处理有变动的部分」就是一句空话（v2.0.1 实测定位）。</summary>
    private sealed class Snapshot
    {
        public readonly Dictionary<string, FileEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> Kids = new(StringComparer.OrdinalIgnoreCase);
        public int DirCount;   // 目录条目数：脏面上限的分母，也是「重扫 N/M 个目录」的 M

        public static Snapshot From(IReadOnlyDictionary<string, FileEntry> entries)
        {
            var snapshot = new Snapshot();
            foreach (var kv in entries)
                snapshot.Add(kv.Key, kv.Value);
            return snapshot;
        }

        public void Add(string key, FileEntry entry)
        {
            var existed = Entries.TryGetValue(key, out var old);
            if (existed && old.IsDir) DirCount--;
            Entries[key] = entry;
            if (entry.IsDir) DirCount++;
            if (existed) return;   // 同键覆盖：父目录的子表里已经有它
            var parent = Parent(key);
            if (!Kids.TryGetValue(parent, out var list))
                Kids[parent] = list = [];
            list.Add(key);
        }

        /// <summary>移除一个目录的整棵子树，含目录自己的条目（目录已消失 / 被同名文件顶替 / 被排除 / 即将整棵重扫）。</summary>
        public void RemoveSubtree(string dir)
        {
            // dir 自己记在它父目录的子表里；后代的条目随各层子表整张摘除，不逐个去父表里删
            //（上万个文件的目录逐个 List.Remove 是二次方开销）
            var parent = Parent(dir);
            if (Kids.TryGetValue(parent, out var siblings))
            {
                siblings.RemoveAll(k => string.Equals(k, dir, StringComparison.OrdinalIgnoreCase));
                if (siblings.Count == 0) Kids.Remove(parent);
            }
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                if (Entries.Remove(d, out var entry) && entry.IsDir) DirCount--;
                if (Kids.Remove(d, out var kids))
                    foreach (var k in kids)
                        stack.Push(k);
            }
        }

        /// <summary>若干目录范围内的条目：目录自身的条目 + 全部后代。开销与范围内条目数成正比。</summary>
        public Dictionary<string, FileEntry> Under(IReadOnlyCollection<string> dirs)
        {
            var result = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>(dirs);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                if (!expanded.Add(d)) continue;
                if (Entries.TryGetValue(d, out var own))
                    result[d] = own;
                if (Kids.TryGetValue(d, out var kids))
                    foreach (var k in kids)
                    {
                        if (Entries.TryGetValue(k, out var entry))
                            result[k] = entry;
                        if (entry.IsDir)
                            stack.Push(k);
                    }
            }
            return result;
        }

        private static string Parent(string key)
        {
            var cut = key.LastIndexOf('/');
            return cut > 0 ? key[..cut] : "";
        }
    }

    private sealed class Side
    {
        public bool Loaded;   // 是否发布过快照（空树≠无快照）
        public Snapshot Snap = new();
        public readonly HashSet<string> Dirty = new(StringComparer.OrdinalIgnoreCase);   // 相对目录（"" = 根目录本身）
        /// <summary>本轮重扫正在处理的标记（v2.0.1）。开始时从 Dirty 挪进来、提交时才移除：
        /// 扫描期间新到的标记留在 Dirty 里活到下一轮</summary>
        public readonly HashSet<string> InFlight = new(StringComparer.OrdinalIgnoreCase);
        public bool RootDirty;   // 监听出错：事件可能整段丢失，快照不可信 → 回退全量
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Side> _sides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>测试接缝：每个脏目录重扫并入快照之后、整轮提交之前被调用一次（参数=目录相对路径）——
    /// 用来确定性地模拟「目录扫完之后才到达的事件」。</summary>
    internal Action<string>? AfterDirScannedForTest { get; set; }

    private Side SideOf(string root)
    {
        if (!_sides.TryGetValue(root, out var side))
            _sides[root] = side = new Side();
        return side;
    }

    /// <summary>
    /// 全量扫描开始前调用（v2.0.1）：清掉上一轮遗留的脏标记。标记改在「扫描开始」清而不是在
    /// 「扫描完成」清——大树两端扫描耗时不同，先扫完的一侧在「扫完 → 发布」窗口里的变动事件
    /// 会被旧实现发布时的 Clear 抹掉：快照既不含这个变动、目录也不再脏，只能等下一次对账兜底。
    /// </summary>
    public void BeginFullScan(string root)
    {
        lock (_gate)
        {
            var side = SideOf(root);
            side.Dirty.Clear();
            side.InFlight.Clear();
            side.RootDirty = false;
        }
    }

    /// <summary>全量扫描完成后发布快照（须与 <see cref="BeginFullScan"/> 成对使用）。不清脏标记：
    /// 扫描开始之后到达的标脏发生在快照之外，必须活到下一轮增量把它重扫进去。</summary>
    public void PublishFull(string root, IReadOnlyDictionary<string, FileEntry> fullScan)
    {
        lock (_gate)
        {
            var side = SideOf(root);
            side.Snap = Snapshot.From(fullScan);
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

    /// <summary>把整个根标脏（监听出错后：下一轮事件通道回退全量）。与「根目录作为普通脏目录」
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

    /// <summary>把一个目录本身（相对路径，"/" 分隔）标脏。给「不是经事件变脏、但下一轮必须回访」的目录用
    /// （v2.0.1）：全量扫描时读不出来的目录、失败的动作与读不了的文件所在的目录。不标的话增量通道不再回访，
    /// 它们会从「读不了」清单与重试武装里消失，界面显示一切正常，实际要等下一次对账才重新出现。</summary>
    public void MarkDirDirty(string root, string relDir)
    {
        lock (_gate)
        {
            SideOf(root).Dirty.Add(relDir.Replace('\\', '/').TrimEnd('/'));
        }
    }

    /// <summary>若干目录范围内的条目（含目录自身条目与全部后代）。增量比对按「两侧重扫目录的并集」
    /// 裁剪本侧快照时用：本侧没重扫的目录，另一侧可能重扫了，它的现状同样要参与比对。
    /// 经目录索引取，不遍历整份快照。</summary>
    public Dictionary<string, FileEntry> EntriesUnder(string root, IReadOnlyCollection<string> dirs)
    {
        lock (_gate)
        {
            return _sides.TryGetValue(root, out var side) ? side.Snap.Under(dirs) : [];
        }
    }

    /// <summary>
    /// 尝试增量产出该侧条目字典。返回 null = 回退全量（无快照 / 根脏 / 脏目录过多 / 扫描中途疑似断线）；
    /// 成功时产出与全量同构的字典并提交快照。读不出来的目录经 reportUnreadable 上报
    /// （与全量扫描同一入口）：保持脏、旧条目原样留在快照里，本轮由通道按「未知」保护。
    /// 全程只触碰脏目录的子树：移除旧子树、并入重扫结果都经目录索引，不遍历整份快照。
    /// </summary>
    public IncrementalScanResult? TryScanSide(string root, ExcludeMatcher filter,
        CancellationToken cancel, Action<string, Exception>? reportUnreadable)
    {
        List<string> dirty;
        Snapshot snap;
        lock (_gate)
        {
            if (!_sides.TryGetValue(root, out var side) || !side.Loaded)
                return null;   // 无快照（启动首轮）：回退全量（Loaded 与条目数无关：空树也是有效快照）
            if (side.RootDirty)
                return null;   // 监听出错后快照不可信：回退全量
            // 上一次调用中途返回或抛异常时留在「处理中」的标记先放回：同一侧的调用是串行的，
            // 开头还有残留就说明上一次没走到提交（半截状态不自愈的话这些目录永远不会被重扫）
            side.Dirty.UnionWith(side.InFlight);
            side.InFlight.Clear();
            snap = side.Snap;
            dirty = [.. side.Dirty];
        }

        if (TooManyDirtyDirs(dirty.Count, snap.DirCount))
            return null;   // 脏面过大：整树重扫更划算

        // 本轮要处理的标记挪进「处理中」（v2.0.1）。提交时只移除这一部分：目录扫完之后才到达的事件
        // 给它补的标记留在 Dirty 里，活到下一轮。旧实现提交时按「开始时抄的名单」整批移除，
        // 把这种新标记一起抹掉——变动既不在快照里、目录也不脏，只能等下一次对账
        lock (_gate)
        {
            var side = SideOf(root);
            side.InFlight.UnionWith(dirty);
            side.Dirty.ExceptWith(dirty);
        }

        // 直接在快照上原地更新（v2.0.1）：不做写时复制是安全的——本方法返回 null 或抛出异常时快照
        // 可能只更新了一半，但调用方（SyncPass）在每一条这样的路径上都会整树重扫后 PublishFull，
        // 或在通道取消/失败后 Reset：半更新的快照不会被任何人读到
        var unreadableNow = new List<string>();   // 本轮读不出来的目录（保持脏 + 上报）
        var rescanned = 0;
        var scopeDirs = new List<string>();       // 本轮实际重扫、现状已知的目录 ＝ 比对范围
        var scannedDirs = new List<string>();     // 本轮已整棵重扫的目录：其下的脏后代不必再扫
        bool rootScanned = false;

        // 由浅到深重扫：父目录的重扫递归覆盖全部后代，子目录的旧条目已随之替换——
        // 轮到子目录时不能再按「已消失」处理，否则会把父目录刚收进来的新条目挤掉（目录被同名文件顶替）
        foreach (var dir in dirty.OrderBy(CountSlashes))
        {
            cancel.ThrowIfCancellationRequested();
            // 目录被排除（或其祖先被排除）：整个子树本就不在快照里，保持不在——
            // 绝不能从目录内部开始扫（排除前缀检查不到，内容会被错误收录）
            if (dir.Length > 0 && (filter.IsExcluded(dir) || ExcludedByAncestor(filter, dir)))
            {
                snap.RemoveSubtree(dir);
                rescanned++;
                continue;
            }
            if (rootScanned || scannedDirs.Any(d => dir.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase)))
                continue;   // 祖先本轮已整棵重扫：本目录的现状与旧条目都已处理过
            var abs = dir.Length == 0 ? root : Path.Combine(root, dir.Replace('/', Path.DirectorySeparatorChar));

            var (state, error) = StatDir(abs);
            if (state == DirState.Unreadable)
            {
                if (dir.Length == 0) return null;   // 根都读不了：全量路径的熔断与完整性复核更完备
                reportUnreadable?.Invoke(dir, error!);
                unreadableNow.Add(dir);   // 读不出来 ≠ 已删除：旧条目留在快照里按「未知」保护，目录保持脏
                continue;
            }
            if (state == DirState.Missing)
            {
                // 目录已消失：它的条目与全部后代移出快照（改名走的是「旧父目录脏」路径，旧名在这里清掉）。
                // 不进比对范围：现状已知的只有「这一侧没了」，对端的处置交给父目录的重扫或下一次全量
                snap.RemoveSubtree(dir);
                rescanned++;
                continue;
            }

            if (state == DirState.File)
            {
                // 目录被同名文件顶替：子树条目移出，文件条目按现状收录
                snap.RemoveSubtree(dir);
                var fi = new FileInfo(abs);
                snap.Add(dir, new FileEntry(dir, fi.Length, fi.LastWriteTimeUtc, IsDir: false));
                rescanned++;
                scopeDirs.Add(dir);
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
            catch (DirectoryNotFoundException)
            {
                // stat 之后、打开之前被删了：按「已消失」处理，下一轮事件（它的 Deleted 事件会标脏父目录）补齐
                snap.RemoveSubtree(dir);
                rescanned++;
                continue;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // 起点自己打不开（无权限等）：上报并保护、保持脏——不能回退全量，否则只要有一个目录
                // 一直读不出来，之后每一轮事件通道都退回全量（增量等于被永久关闭）
                reportUnreadable?.Invoke(dir, ex);
                unreadableNow.Add(dir);
                continue;
            }
            catch (Exception ex) when (ex is IOException)
            {
                // 其余 IO 失败（连续读不出来且子树根复核不达 = 疑似断线）：保守起见整轮回退全量
                reportUnreadable?.Invoke(dir, ex);
                return null;
            }

            // 先移除该目录的旧快照子树，再并入重扫结果（新增/更新/删除一次到位）。
            // 目录条目自身在 ScanSubtree 的产出里（v2.0.1）：它要和全量一样过「空壳目录清理」——
            // 子内容全被排除的目录全量会丢弃，这里无条件补回会让增量与全量不一致
            snap.RemoveSubtree(dir);
            foreach (var kv in subtree)
                snap.Add(kv.Key, kv.Value);
            rescanned++;
            scopeDirs.Add(dir);
            if (dir.Length == 0) rootScanned = true; else scannedDirs.Add(dir);
            unreadableNow.AddRange(sideUnreadable);
            AfterDirScannedForTest?.Invoke(dir);
        }

        lock (_gate)
        {
            var side = SideOf(root);
            side.InFlight.ExceptWith(dirty);   // 只移除本轮处理过的；扫描期间新到的标记一直在 Dirty 里
            foreach (var u in unreadableNow)
                side.Dirty.Add(u);   // 读不出来的目录保持脏：下一轮事件通道再试（本轮按未知保护）
            return new IncrementalScanResult(snap.Entries, rescanned, snap.DirCount, scopeDirs);
        }
    }

    private enum DirState { Dir, File, Missing, Unreadable }

    /// <summary>测试诊断：目录现状判定的文字形式（dir / file / missing / unreadable）。</summary>
    internal static string ProbeDirStateForTest(string abs)
        => StatDir(abs).State.ToString().ToLowerInvariant();

    /// <summary>目录现状：是目录 / 被同名文件顶替 / 确实不存在 / 读不出来。
    /// 不用 Directory.Exists——它把「没有权限」也报成 false，读不出来的目录会被当成已删除
    /// 而把整棵子树移出快照，比对器再把它当成「这一侧删除」传播到对端。</summary>
    private static (DirState State, Exception? Error) StatDir(string abs)
    {
        try
        {
            var attrs = File.GetAttributes(abs);
            return ((attrs & FileAttributes.Directory) != 0 ? DirState.Dir : DirState.File, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (DirState.Missing, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (DirState.Unreadable, ex);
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

    /// <summary>测试诊断：一侧是否被「监听出错」整体标脏（生产代码不用）。</summary>
    internal bool IsRootDirtyForTest(string root)
    {
        lock (_gate)
        {
            return _sides.TryGetValue(root, out var s) && s.RootDirty;
        }
    }

    /// <summary>测试诊断：一侧是否已有可用快照（通道失败/取消/根不可达后应为 false）。</summary>
    internal bool IsPublishedForTest(string root)
    {
        lock (_gate)
        {
            return _sides.TryGetValue(root, out var s) && s.Loaded;
        }
    }

    private static int CountSlashes(string relPath)
    {
        var n = 0;
        foreach (var c in relPath)
            if (c == '/') n++;
        return n;
    }
}
