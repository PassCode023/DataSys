using System.Text.RegularExpressions;
using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;
using SyncMode = DataSys.Core.Model.SyncMode;

namespace DataSys.Tests;

/// <summary>
/// v2.0.1 回归（v2.0.0 发布后代码评估发现的 P0）：S3 增量比对的「范围」必须取两侧脏目录的并集，
/// 两侧快照都按并集裁剪——旧实现各侧只取「自己重扫过的目录」，只有一侧的子目录变动时另一侧参与
/// 比对的条目为空，比对器把这一侧当成「整个文件夹被删」：双向模式删掉本侧未变的文件、单向模式整目录重拷。
/// v2.0.0 的等价性测试把变更都放在根目录（范围含根 = 不裁剪），所以没拦住。
/// 正确性判据（总纲）：同一磁盘状态与同一基线下，增量通道的动作、基线、两端磁盘状态与全量通道完全一致。
/// </summary>
public class IncrementalScopedDiffTests
{
    private static string NewRoot(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-incrscope-{tag}-{Guid.NewGuid():N}");

    /// <summary>内存基线库：与 CachedStateStore 同契约（LoadBaseline 恒返回同一实例，改动必须走 Remove）。</summary>
    private sealed class MemoryStore : IStateStore
    {
        private readonly Dictionary<string, FileEntry> _baseline = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, FileEntry> LoadBaseline() => _baseline;
        public void Upsert(IEnumerable<FileEntry> entries)
        {
            foreach (var e in entries) _baseline[e.RelPath] = e;
        }
        public void Remove(IEnumerable<string> relPaths)
        {
            foreach (var p in relPaths) _baseline.Remove(p);
        }
    }

    /// <summary>修改时间走逻辑时钟（每步 +5 秒）：两套世界的磁盘元数据逐位相同，裁决结果可比。</summary>
    private sealed class LogicalClock(DateTime start)
    {
        public DateTime Now { get; private set; } = start;
        public DateTime Tick() => Now = Now.AddSeconds(5);
    }

    /// <summary>一套沙盒（本地根/远程根/基线库/可选的增量快照）。</summary>
    private sealed class World(string root, bool incremental)
    {
        public string L { get; } = Path.Combine(root, "L");
        public string R { get; } = Path.Combine(root, "R");
        public MemoryStore Store { get; } = new();
        public ScanSnapshotStore? Snaps { get; } = incremental ? new ScanSnapshotStore() : null;

        public SyncPassResult Run(SyncMode mode, ExcludeMatcher filter, bool full)
            => SyncPass.Run(mode, L, R, Store, filter, new SyncPassOptions
            {
                Incremental = Snaps,
                ForceFullScan = full,
                VerifyAfterCopy = false,
            });

        /// <summary>镜像 runner 收尾（v2.0.1）：引擎自己写过的目录标脏——不依赖监听事件的到达时序。</summary>
        public void MarkWritten(SyncPassResult result)
        {
            if (Snaps is { } s) SyncTaskRunner.MarkWrittenDirty(s, L, R, result.AffectedFiles);
        }

        /// <summary>镜像 runner 的监听事件标脏（v2.0.1 抽成静态规则，测试与生产同一入口）。</summary>
        public void Event(bool isLocal, string fullPath, string? oldFullPath = null)
        {
            if (Snaps is { } s) SyncTaskRunner.MarkEventDirty(s, L, R, isLocal, fullPath, oldFullPath);
        }

        /// <summary>磁盘现状：每条「相对路径|目录 或 大小+内容哈希」，排序后的清单。
        /// 冲突副本名里的时间戳两套世界不同，归一成 .conflict-T（同一文件的多份副本作为重复条目逐份比对）。</summary>
        public List<string> Disk(bool isLocal)
        {
            var rootPath = isLocal ? L : R;
            var rows = new List<string>();
            foreach (var d in Directory.GetDirectories(rootPath, "*", SearchOption.AllDirectories))
                rows.Add($"{Key(Rel(rootPath, d))}|D");
            foreach (var f in Directory.GetFiles(rootPath, "*", SearchOption.AllDirectories))
                rows.Add($"{Key(Rel(rootPath, f))}|F:{new FileInfo(f).Length}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}");
            rows.Sort(StringComparer.OrdinalIgnoreCase);
            return rows;
        }

        /// <summary>基线：每条「相对路径|目录 或 大小」，排序后的清单（冲突副本名同样归一）。</summary>
        public List<string> Baseline()
        {
            var rows = Store.LoadBaseline().Select(kv => $"{Key(kv.Key)}|{(kv.Value.IsDir ? "D" : "F")}:{kv.Value.Size}").ToList();
            rows.Sort(StringComparer.OrdinalIgnoreCase);
            return rows;
        }
    }

    private static readonly Regex ConflictStamp = new(@"\.conflict-[0-9\-]+", RegexOptions.IgnoreCase);
    private static string Key(string rel) => ConflictStamp.Replace(rel, ".conflict-T");
    private static string Rel(string root, string full) => Path.GetRelativePath(root, full).Replace('\\', '/');

    private static void AssertSame(List<string> a, List<string> b, string what, string context)
    {
        var onlyA = a.Except(b, StringComparer.OrdinalIgnoreCase).Take(6);
        var onlyB = b.Except(a, StringComparer.OrdinalIgnoreCase).Take(6);
        var diff = string.Join("; ", onlyA.Select(x => "+" + x).Concat(onlyB.Select(x => "-" + x)));
        Assert.True(diff.Length == 0, $"{context}：{what}不一致（全量 {a.Count} 条 / 增量 {b.Count} 条）{diff}");
    }

    private static void AssertSameWorld(World a, World b, string context)
    {
        AssertSame(a.Disk(true), b.Disk(true), "本地磁盘", context);
        AssertSame(a.Disk(false), b.Disk(false), "远程磁盘", context);
        AssertSame(a.Baseline(), b.Baseline(), "基线", context);
    }

    private static void AssertSamePass(SyncPassResult a, SyncPassResult b, string context)
    {
        var sa = $"{a.Copied}/{a.Deleted}/{a.Renamed}/{a.Conflicts}/{a.Failures.Count}";
        var sb = $"{b.Copied}/{b.Deleted}/{b.Renamed}/{b.Conflicts}/{b.Failures.Count}";
        static string Records(SyncPassResult r) => string.Join(", ", (r.Actions ?? []).Select(x => $"{x.Kind}[{x.Direction}] {x.RelPath}{(x.Detail is null ? "" : " → " + x.Detail)}"));
        Assert.True(sa == sb, $"{context}：动作计数（复制/删除/改名/冲突/失败）不一致 全量={sa} 增量={sb}；" +
                             $"增量记录=[{Records(b)}] 全量记录=[{Records(a)}]");
        Assert.True(b.Failures.Count == 0, $"{context}：增量通道有失败 {string.Join(" | ", b.Failures.Select(f => f.Reason))}");
    }

    private static void Seed(params string[] sides)
    {
        foreach (var side in sides)
        {
            Directory.CreateDirectory(Path.Combine(side, "docs"));
            Directory.CreateDirectory(Path.Combine(side, "docs", "sub"));
            Directory.CreateDirectory(Path.Combine(side, "other"));
            File.WriteAllText(Path.Combine(side, "docs", "keep1.txt"), "keep-one-content");
            File.WriteAllText(Path.Combine(side, "docs", "keep2.txt"), "keep-two-content");
            File.WriteAllText(Path.Combine(side, "docs", "edit.txt"), "v1");
            File.WriteAllText(Path.Combine(side, "docs", "sub", "deep.txt"), "deep-content");
            File.WriteAllText(Path.Combine(side, "other", "o.txt"), "other-content");
            File.WriteAllText(Path.Combine(side, "top.txt"), "top");
        }
    }

    [Theory]
    [InlineData(SyncMode.Bidirectional)]
    [InlineData(SyncMode.ToRemote)]
    [InlineData(SyncMode.ToLocal)]
    public void 单侧子目录变动_三种模式下增量通道与全量通道完全一致(SyncMode mode)
    {
        var root = NewRoot("oneside");
        var full = new World(Path.Combine(root, "A"), incremental: false);
        var inc = new World(Path.Combine(root, "B"), incremental: true);
        try
        {
            Seed(full.L, full.R, inc.L, inc.R);
            full.Run(mode, ExcludeMatcher.None, full: true);
            var first = inc.Run(mode, ExcludeMatcher.None, full: true);
            Assert.Null(first.ScanNote);
            AssertSameWorld(full, inc, "首轮全量之后");

            // 只在一侧的子目录里改一个文件（另一侧没有任何事件）——最常见的真实场景
            var changeRemote = mode == SyncMode.ToLocal;
            var side = changeRemote ? inc.R : inc.L;
            File.WriteAllText(Path.Combine(side, "docs", "edit.txt"), "v2-longer");
            File.WriteAllText(Path.Combine(changeRemote ? full.R : full.L, "docs", "edit.txt"), "v2-longer");
            inc.Event(isLocal: !changeRemote, Path.Combine(side, "docs", "edit.txt"));

            var expected = full.Run(mode, ExcludeMatcher.None, full: true);
            var actual = inc.Run(mode, ExcludeMatcher.None, full: false);
            Assert.NotNull(actual.ScanNote);
            Assert.Contains("增量", actual.ScanNote);
            AssertSamePass(expected, actual, "单侧子目录修改");
            AssertSameWorld(full, inc, "单侧子目录修改");
            Assert.True(actual.Copied == 1 && actual.Deleted == 0, "只应复制被改的那一个文件");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void 双向_引擎写过的目录_下一轮增量必须重扫_不依赖监听事件时序()
    {
        // 回归时序缺口（v2.0.1）：引擎把文件写到对端后，对端该目录的快照是旧的；只靠监听事件标脏时，
        // 事件晚于下一轮通道到达就会拿旧快照比对（本侧「刚同步过去的文件」对对端「不存在」= 误判对端删除 → 删本侧）。
        // 收尾必须按受影响清单同步标脏。
        var root = NewRoot("selfwrite");
        var full = new World(Path.Combine(root, "A"), incremental: false);
        var inc = new World(Path.Combine(root, "B"), incremental: true);
        try
        {
            Seed(full.L, full.R, inc.L, inc.R);
            full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);
            inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);

            // 第 1 轮：本地 docs 新增一个文件 → 增量通道复制到远程（引擎写入远程 docs）
            Write(full, inc, "docs/added.txt", "added-content");
            inc.Event(isLocal: true, Full(inc.L, "docs/added.txt"));
            var p1 = inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: false);
            inc.MarkWritten(p1);   // 不给对端的监听事件留时间——下一轮立刻开始
            full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);

            // 第 2 轮：本地 docs 再改一个文件。远程 docs 的快照若仍是旧的（没有 added.txt），
            // 旧实现会把本地的 added.txt 当成「远程已删除」而删除本地文件
            Write(full, inc, "docs/edit.txt", "v2-longer");
            inc.Event(isLocal: true, Full(inc.L, "docs/edit.txt"));
            var p2 = inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: false);
            inc.MarkWritten(p2);
            var e2 = full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);

            AssertSamePass(e2, p2, "引擎写入后的下一轮");
            AssertSameWorld(full, inc, "引擎写入后的下一轮");
            Assert.True(File.Exists(Path.Combine(inc.L, "docs", "added.txt")), "上一轮刚同步过去的文件不得被删除");
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData(SyncMode.Bidirectional)]
    [InlineData(SyncMode.ToRemote)]
    public void 子目录被删除_范围含目录条目_增量通道与全量通道一致(SyncMode mode)
    {
        // 删 docs/sub 只标脏父目录 docs（真正的子目录范围）：sub 的目录条目与其下文件都要像全量那样处理
        var root = NewRoot("dirgone");
        var full = new World(Path.Combine(root, "A"), incremental: false);
        var inc = new World(Path.Combine(root, "B"), incremental: true);
        try
        {
            Seed(full.L, full.R, inc.L, inc.R);
            full.Run(mode, ExcludeMatcher.None, full: true);
            inc.Run(mode, ExcludeMatcher.None, full: true);

            foreach (var w in new[] { full, inc })
                Directory.Delete(Path.Combine(w.L, "docs", "sub"), recursive: true);
            inc.Event(isLocal: true, Full(inc.L, "docs/sub"));

            var expected = full.Run(mode, ExcludeMatcher.None, full: true);
            var actual = inc.Run(mode, ExcludeMatcher.None, full: false);
            Assert.True(expected.Deleted >= 1, "全量通道应删除对端的子目录内容");
            AssertSamePass(expected, actual, "子目录删除");
            AssertSameWorld(full, inc, "子目录删除");
            Assert.False(Directory.Exists(Path.Combine(inc.R, "docs", "sub")), "对端的空目录应一并移除（与全量一致）");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void 目录被同名文件顶替_父目录重扫后子目录条目不得把新文件挤掉()
    {
        // docs/sub 被删、同名文件 docs/sub 顶替：父目录 docs 与子目录 sub 同脏。父目录的重扫已把
        // 「sub 现在是文件」收进快照；轮到 sub 自己时不能再按「目录已消失」把刚收进来的条目移出
        var root = NewRoot("swap");
        var full = new World(Path.Combine(root, "A"), incremental: false);
        var inc = new World(Path.Combine(root, "B"), incremental: true);
        try
        {
            Seed(full.L, full.R, inc.L, inc.R);
            full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);
            inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);

            foreach (var w in new[] { full, inc })
            {
                Directory.Delete(Path.Combine(w.L, "docs", "sub"), recursive: true);
                File.WriteAllText(Path.Combine(w.L, "docs", "sub"), "now-a-file");
            }
            inc.Event(isLocal: true, Full(inc.L, "docs/sub"));            // Deleted（旧目录）/ Created（新文件）→ 父目录
            inc.Event(isLocal: true, Full(inc.L, "docs/sub/deep.txt"));   // 子项的尾随事件：把 sub 自己也标脏

            var expected = full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);
            var actual = inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: false);
            AssertSamePass(expected, actual, "目录被文件顶替");
            AssertSameWorld(full, inc, "目录被文件顶替");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void 跨目录移动_新旧父目录都标脏时_增量通道识别为改名()
    {
        var root = NewRoot("movedoc");
        var full = new World(Path.Combine(root, "A"), incremental: false);
        var inc = new World(Path.Combine(root, "B"), incremental: true);
        try
        {
            Seed(full.L, full.R, inc.L, inc.R);
            full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);
            inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);

            foreach (var w in new[] { full, inc })
                File.Move(Path.Combine(w.L, "docs", "sub", "deep.txt"), Path.Combine(w.L, "other", "moved.txt"));
            inc.Event(isLocal: true, Full(inc.L, "other/moved.txt"), Full(inc.L, "docs/sub/deep.txt"));

            var expected = full.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);
            var actual = inc.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: false);
            Assert.True(expected.Renamed == 1, $"全量通道应识别为改名，实际 {expected.Renamed}");
            AssertSamePass(expected, actual, "跨目录移动");
            AssertSameWorld(full, inc, "跨目录移动");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void 漏掉的事件_下一次全量对账纠正()
    {
        // 总纲 S3 测试 4：事件丢失窗口内的变动，增量通道看不到（文档化的风险），周期对账必须补上
        var root = NewRoot("lost");
        var w = new World(root, incremental: true);
        try
        {
            Seed(w.L, w.R);
            w.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);

            File.WriteAllText(Path.Combine(w.L, "docs", "edit.txt"), "v2-longer");     // 没有任何事件（模拟丢失）
            File.WriteAllText(Path.Combine(w.L, "other", "o.txt"), "o2-changed");      // 另一个目录的真实事件
            w.Event(isLocal: true, Full(w.L, "other/o.txt"));

            var inc = w.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: false);
            Assert.Equal("v1", File.ReadAllText(Path.Combine(w.R, "docs", "edit.txt")));   // 窗口内：还没同步
            Assert.Equal("o2-changed", File.ReadAllText(Path.Combine(w.R, "other", "o.txt")));

            var poll = w.Run(SyncMode.Bidirectional, ExcludeMatcher.None, full: true);
            Assert.Null(poll.ScanNote);
            Assert.Equal("v2-longer", File.ReadAllText(Path.Combine(w.R, "docs", "edit.txt")));   // 对账后：补上
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void 全量扫描期间到达的标脏_发布快照时不得被冲掉()
    {
        // 大树两端扫描耗时不同：先扫完的一侧在「扫完 → 发布」窗口里的变动事件会被旧实现的 Dirty.Clear() 抹掉，
        // 快照既不含这个变动、目录也不再脏 → 只能等下一次对账（增量开启后最长 15 分钟）
        var root = NewRoot("publish");
        var l = Path.Combine(root, "L");
        try
        {
            Directory.CreateDirectory(Path.Combine(l, "docs"));
            File.WriteAllText(Path.Combine(l, "docs", "a.txt"), "a");
            var store = new ScanSnapshotStore();
            var filter = ExcludeMatcher.None;

            store.BeginFullScan(l);
            var scanned = TreeScanner.Scan(l, filter);   // 扫描完成后磁盘才变：
            File.WriteAllText(Path.Combine(l, "docs", "b.txt"), "b");
            store.MarkDirtyByFullPath(l, Full(l, "docs/b.txt"));
            store.PublishFull(l, scanned);

            Assert.Contains("docs", store.DirtyForTest(l));   // 标脏必须活过发布
            var inc = store.TryScanSide(l, filter, CancellationToken.None, null);
            Assert.NotNull(inc);
            Assert.True(inc!.Entries.ContainsKey("docs/b.txt"), "下一轮增量必须看到扫描后才写入的文件");
            Assert.DoesNotContain("docs", store.DirtyForTest(l));   // 重扫过即清
        }
        finally { TryDelete(root); }
    }


    // ---------- 多轮随机等价性：A 永远全量，B 只走增量（按总纲标脏规则 + 引擎写入标脏） ----------

    private enum Op { CreateFile, ModifyFile, DeleteFile, RenameInDir, MoveAcrossDirs, CreateDir, DeleteEmptyDir, CreateTree, RenameDir, BothSidesConflict }

    /// <summary>随机操作维护的状态：相对目录清单（"" = 根）与相对文件清单。</summary>
    private sealed class Model
    {
        public List<string> Dirs { get; } = ["", "docs", "docs/sub", "other"];
        public List<string> Files { get; } = [];
        public bool IsLeaf(string rel, IReadOnlyList<string> dirs) => !dirs.Any(d => d.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void 多轮随机操作_增量通道与全量通道逐轮等价()
    {
        var root = NewRoot("random");
        var full = new World(Path.Combine(root, "A"), incremental: false);
        var inc = new World(Path.Combine(root, "B"), incremental: true);
        var filter = new ExcludeMatcher(["skip*"]);   // 排除规则同时参与：被排除的名字不进快照
        var rng = new Random(20261218);               // 固定种子：失败可复现
        var clock = new LogicalClock(new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc));
        var model = new Model();
        try
        {
            foreach (var w in new[] { full, inc })
            {
                Directory.CreateDirectory(w.R);
                Directory.CreateDirectory(Full(w.L, "docs/sub"));
                Directory.CreateDirectory(Full(w.L, "other"));
            }
            foreach (var (rel, text) in new[] { ("docs/a.txt", "a"), ("docs/sub/b.txt", "b"), ("other/c.txt", "c") })
            {
                Write(full, inc, rel, text);
                model.Files.Add(rel);
            }
            full.Run(SyncMode.Bidirectional, filter, full: true);
            var first = inc.Run(SyncMode.Bidirectional, filter, full: true);
            inc.MarkWritten(first);   // 与 runner 一致：首轮全量的快照发布在动作执行之前，引擎写过的目录收尾标脏
            Assert.Null(first.ScanNote);
            AssertSameWorld(full, inc, "初始全量");
            var incrementalPasses = 0;

            const int steps = 400;
            for (var step = 0; step < steps; step++)
            {
                var op = Apply(rng, step, full, inc, clock, model);

                var expected = full.Run(SyncMode.Bidirectional, filter, full: true);
                SyncPassResult actual;
                if (step % 25 == 24)
                    actual = inc.Run(SyncMode.Bidirectional, filter, full: true);   // 周期对账：强制全量
                else
                {
                    actual = inc.Run(SyncMode.Bidirectional, filter, full: false);
                    if (actual.ScanNote is not null) incrementalPasses++;
                }
                inc.MarkWritten(actual);
                var context = $"step {step}（{op}）";
                string Listing(World w, string rel)
                    => Directory.Exists(Full(w.L, rel))
                        ? string.Join(",", Directory.GetFileSystemEntries(Full(w.L, rel)).Select(Path.GetFileName))
                        : "(不存在)";
                AssertSamePass(expected, actual, context + $" | 全量世界 other=[{Listing(full, "other")}] 增量世界 other=[{Listing(inc, "other")}]");
                AssertSameWorld(full, inc, context);
            }

            Assert.True(incrementalPasses > steps / 2, $"多数轮次应真正走增量，实际 {incrementalPasses}/{steps}");
        }
        finally { TryDelete(root); }
    }

    private static string Full(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

    private static string Parent(string rel)
    {
        var cut = rel.LastIndexOf('/');
        return cut < 0 ? "" : rel[..cut];
    }

    private static string Under(string dir, string name) => dir.Length == 0 ? name : $"{dir}/{name}";

    private static void Write(World a, World b, string rel, string content, DateTime? mtime = null)
    {
        foreach (var w in new[] { a, b })
        {
            var p = Full(w.L, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, content);
            if (mtime is { } t) File.SetLastWriteTimeUtc(p, t);
        }
    }

    private static void MoveBoth(World a, World b, string from, string to)
    {
        foreach (var w in new[] { a, b })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(w.L, to))!);
            File.Move(Full(w.L, from), Full(w.L, to));   // 改名保留原修改时间（与资源管理器一致）
        }
    }

    /// <summary>在两套世界里做同一个改动，并在增量世界按总纲的标脏规则登记「监听事件」。返回操作名。</summary>
    private static string Apply(Random rng, int step, World full, World inc, LogicalClock clock, Model model)
    {
        var now = clock.Tick();
        var dirs = model.Dirs;
        var files = model.Files;
        string PickDir() => dirs[rng.Next(dirs.Count)];
        T Pick<T>(IReadOnlyList<T> source, Func<T, bool> ok)
        {
            var candidates = source.Where(ok).ToList();   // 先筛后随机：合格对象只有一个时也必须选得到
            return candidates[rng.Next(candidates.Count)];
        }
        bool OnDisk(string rel) => File.Exists(Full(inc.L, rel));
        bool EmptyDir(string rel) => !Directory.EnumerateFileSystemEntries(Full(full.L, rel)).Any()
                                      && !Directory.EnumerateFileSystemEntries(Full(inc.L, rel)).Any();
        bool Leaf(string rel) => model.IsLeaf(rel, dirs);

        void Modify()
        {
            var rel = Pick(files, OnDisk);
            Write(full, inc, rel, $"modify-{step}-" + new string('x', step % 7), now);
            inc.Event(isLocal: true, Full(inc.L, rel));
        }
        void Create()
        {
            var rel = Under(PickDir(), rng.Next(0, 6) == 0 ? $"skip{step}.txt" : $"n{step}.txt");   // 少量被排除的名字
            Write(full, inc, rel, $"create-{step}", now);
            files.Add(rel);
            inc.Event(isLocal: true, Full(inc.L, rel));
        }

        switch ((Op)rng.Next(0, 10))
        {
            case Op.CreateFile when files.Count < 90:
                Create();
                return "新建文件";
            case Op.ModifyFile when files.Count > 0:
                Modify();
                return "修改文件";
            case Op.DeleteFile when files.Count > 0:
            {
                var rel = Pick(files, OnDisk);
                foreach (var w in new[] { full, inc }) File.Delete(Full(w.L, rel));
                files.Remove(rel);
                inc.Event(isLocal: true, Full(inc.L, rel));
                return "删除文件";
            }
            case Op.RenameInDir when files.Count > 0:
            {
                var rel = Pick(files, OnDisk);
                var to = Under(Parent(rel), $"r{step}.txt");
                MoveBoth(full, inc, rel, to);
                files.Remove(rel);
                files.Add(to);
                inc.Event(isLocal: true, Full(inc.L, to), Full(inc.L, rel));
                return "同目录改名";
            }
            case Op.MoveAcrossDirs when files.Count > 0 && dirs.Count > 1:
            {
                var rel = Pick(files, OnDisk);
                var to = Under(PickDir(), $"m{step}.txt");
                MoveBoth(full, inc, rel, to);
                files.Remove(rel);
                files.Add(to);
                inc.Event(isLocal: true, Full(inc.L, to), Full(inc.L, rel));   // 旧父目录 + 新父目录
                return "跨目录移动";
            }
            case Op.CreateDir when dirs.Count < 16:
            {
                var rel = Under(PickDir(), $"d{step}");
                foreach (var w in new[] { full, inc }) Directory.CreateDirectory(Full(w.L, rel));
                dirs.Add(rel);
                inc.Event(isLocal: true, Full(inc.L, rel));
                return "新建目录";
            }
            case Op.DeleteEmptyDir when dirs.Count > 4 && dirs.Any(d => d.Length > 0 && Leaf(d) && EmptyDir(d)):
            {
                var rel = Pick(dirs, d => d.Length > 0 && Leaf(d) && EmptyDir(d));
                foreach (var w in new[] { full, inc }) Directory.Delete(Full(w.L, rel));
                dirs.Remove(rel);
                inc.Event(isLocal: true, Full(inc.L, rel));
                return "删除空目录";
            }
            case Op.CreateTree when dirs.Count < 12:
            {
                var rel = Under(PickDir(), $"t{step}");
                foreach (var w in new[] { full, inc })
                {
                    Directory.CreateDirectory(Full(w.L, rel));
                    Directory.CreateDirectory(Full(w.L, rel + "/in"));
                }
                dirs.Add(rel);
                dirs.Add(rel + "/in");
                var f1 = $"{rel}/in/f{step}.txt";
                Write(full, inc, f1, $"tree-{step}", now);
                files.Add(f1);
                inc.Event(isLocal: true, Full(inc.L, rel));         // 新目录
                inc.Event(isLocal: true, Full(inc.L, rel + "/in")); // 新子目录
                inc.Event(isLocal: true, Full(inc.L, f1));          // 新文件
                return "新建子树";
            }
            case Op.RenameDir when dirs.Any(d => d.Contains('/') && Leaf(d)):
            {
                var rel = Pick(dirs, d => d.Contains('/') && Leaf(d));
                var to = Under(Parent(rel), $"rd{step}");
                foreach (var w in new[] { full, inc }) Directory.Move(Full(w.L, rel), Full(w.L, to));
                dirs.Remove(rel);
                dirs.Add(to);
                for (var i = 0; i < files.Count; i++)
                    if (files[i].StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase))
                        files[i] = to + files[i][rel.Length..];
                inc.Event(isLocal: true, Full(inc.L, to), Full(inc.L, rel));   // 旧父目录 + 新父目录，子树整棵重扫
                return "目录改名";
            }
            case Op.BothSidesConflict when files.Count > 0:
            {
                var rel = Pick(files, OnDisk);
                Write(full, inc, rel, $"local-{step}", now);
                inc.Event(isLocal: true, Full(inc.L, rel));
                var remoteTime = now.AddSeconds(step % 2 == 0 ? 1 : 9);   // 时间相同（容差内）本地胜 / 远程更新远程胜
                foreach (var w in new[] { full, inc })
                {
                    var p = Full(w.R, rel);
                    File.WriteAllText(p, $"remote-{step}-longer");
                    File.SetLastWriteTimeUtc(p, remoteTime);
                }
                inc.Event(isLocal: false, Full(inc.R, rel));
                return "两端同改";
            }
            default:
                // 条件不满足（文件/目录数达到上限或没有合适对象）：退化成「改一个已有文件 / 新建一个」
                if (files.Count > 0 && rng.Next(0, 2) == 0) { Modify(); return "修改文件（回退）"; }
                Create();
                return "新建文件（回退）";
        }
    }

    private static void TryDelete(string root)
    {
        for (var i = 0; i < 5; i++)
        {
            try { Directory.Delete(root, recursive: true); return; }
            catch { Thread.Sleep(100); }
        }
    }
}
