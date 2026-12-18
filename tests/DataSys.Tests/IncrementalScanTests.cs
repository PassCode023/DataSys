using System.Diagnostics;
using DataSys.Core;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;
using Xunit.Abstractions;

namespace DataSys.Tests;

/// <summary>
/// v2.0.0 S3 阶段一：增量扫描。
/// 正确性判据（总纲）：同一磁盘状态下，增量产出与 TreeScanner.Scan 全量产出逐条目一致——
/// 随机操作序列（固定种子可复现）反复对照全量。回退规则：无快照/根脏/脏面过大。
/// v2.0.1：随机步骤提到 1000 步、操作集补齐跨目录移动/目录改名/排除规则；全量发布改为
/// BeginFullScan → 扫描 → PublishFull 三步（扫描期间到达的标脏不再被发布冲掉）；
/// 「目录消失」与「读不出来」分开处理；空壳目录与全量同口径。
/// </summary>
public class IncrementalScanTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-incr-{Guid.NewGuid():N}");
    private string Local => Path.Combine(_root, "L");

    private readonly ExcludeMatcher _filter = ExcludeMatcher.None;

    private static readonly string[] Content = ["alpha", "beta", "gamma", "delta- longer text", "ε"];

    /// <summary>与 SyncPass 的全量路径同一顺序：先清脏标记，再扫描，最后发布（扫描期间的标脏活到发布之后）。</summary>
    private static void FullPublish(ScanSnapshotStore store, string root, ExcludeMatcher filter)
    {
        store.BeginFullScan(root);
        store.PublishFull(root, TreeScanner.Scan(root, filter));
    }

    private static string Full(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
    private static string Parent(string rel)
    {
        var cut = rel.LastIndexOf('/');
        return cut < 0 ? "" : rel[..cut];
    }
    private static string Under(string dir, string name) => dir.Length == 0 ? name : $"{dir}/{name}";

    /// <summary>随机操作维护的状态：相对目录清单（"" = 根）与相对文件清单。</summary>
    private sealed class Model
    {
        public List<string> Dirs { get; } = [""];
        public List<string> Files { get; } = [];
        public bool IsLeaf(string rel, IReadOnlyList<string> dirs) => !dirs.Any(d => d.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void 随机操作序列_增量产出与全量逐条目一致()
    {
        // 总纲要求不少于 1000 步、固定种子；操作集：新建/修改/删除文件、同目录改名、跨目录移动、
        // 新建/删除目录、目录改名、被排除的名字（skip*）、周期性全量
        var filter = new ExcludeMatcher(["skip*"]);
        try
        {
            Directory.CreateDirectory(Local);
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, filter);

            var rng = new Random(20261217);       // 固定种子：失败可复现
            var model = new Model();
            var incrementalSteps = 0;

            for (var step = 0; step < 1000; step++)
            {
                var op = DoRandomOp(store, rng, step, model, filter);

                // 每步都做一次增量并与全量对照；回退全量（脏面过大等）时镜像生产语义：发布快照后继续
                var dirtyBefore = store.DirtyForTest(Local);
                var incremental = store.TryScanSide(Local, filter, CancellationToken.None, null);
                var full = TreeScanner.Scan(Local, filter);
                if (incremental is null)
                {
                    FullPublish(store, Local, filter);
                    continue;
                }
                incrementalSteps++;
                try
                {
                    AssertSameAs(full, incremental.Entries);
                }
                catch (Xunit.Sdk.XunitException)
                {
                    throw new InvalidOperationException(
                        $"step={step} op={op} dirtyBefore=[{string.Join(",", dirtyBefore.Take(12))}] " +
                        $"rescanned={incremental.RescannedDirs}/{incremental.TotalDirs} " +
                        $"dirs=[{string.Join(",", model.Dirs.Take(12))}] files={model.Files.Count} " +
                        $"磁盘根=[{string.Join(",", Directory.GetFileSystemEntries(Local).Select(Path.GetFileName).Take(12))}]");
                }
            }

            Assert.True(incrementalSteps > 700, $"多数步骤应真正走增量，实际 {incrementalSteps}/1000");
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    /// <summary>做一次随机改动并按总纲的标脏规则登记「监听事件」（新父目录 + 旧父目录）。返回操作名。</summary>
    private string DoRandomOp(ScanSnapshotStore store, Random rng, int step, Model model, ExcludeMatcher filter)
    {
        var dirs = model.Dirs;
        var files = model.Files;
        string PickDir() => dirs[rng.Next(dirs.Count)];
        T Pick<T>(IReadOnlyList<T> source, Func<T, bool> ok)
        {
            var candidates = source.Where(ok).ToList();
            return candidates[rng.Next(candidates.Count)];
        }
        bool OnDisk(string rel) => File.Exists(Full(Local, rel));
        bool EmptyDir(string rel) => !Directory.EnumerateFileSystemEntries(Full(Local, rel)).Any();
        bool Leaf(string rel) => model.IsLeaf(rel, dirs);
        void Mark(string rel) => store.MarkDirtyByFullPath(Local, Full(Local, rel));
        void Modify()
        {
            var rel = Pick(files, OnDisk);
            File.WriteAllText(Full(Local, rel), $"mod-{step}-" + new string('x', step % 50));
            Mark(rel);
        }
        void Create()
        {
            var rel = Under(PickDir(), rng.Next(0, 6) == 0 ? $"skip{step}.txt" : $"f{step}.txt");   // 少量被排除的名字
            File.WriteAllText(Full(Local, rel), Content[step % Content.Length] + step);
            files.Add(rel);
            Mark(rel);
        }

        switch (rng.Next(0, 100))
        {
            case < 26 when files.Count < 90:
                Create();
                return "新建文件";
            case < 44 when files.Count > 0:
                Modify();
                return "修改文件";
            case < 54 when files.Count > 0:
            {
                var rel = Pick(files, OnDisk);
                File.Delete(Full(Local, rel));
                files.Remove(rel);
                Mark(rel);
                return "删除文件";
            }
            case < 60 when files.Count > 0:
            {
                var rel = Pick(files, OnDisk);
                var to = Under(Parent(rel), $"r{step}.txt");
                File.Move(Full(Local, rel), Full(Local, to));
                files.Remove(rel);
                files.Add(to);
                Mark(rel);   // 同目录改名：新旧父目录是同一个
                return "同目录改名";
            }
            case < 66 when files.Count > 0 && dirs.Count > 1:
            {
                var rel = Pick(files, OnDisk);
                var to = Under(PickDir(), $"m{step}.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(Full(Local, to))!);
                File.Move(Full(Local, rel), Full(Local, to));
                files.Remove(rel);
                files.Add(to);
                Mark(rel);
                Mark(to);   // 跨目录移动：旧父目录 + 新父目录
                return "跨目录移动";
            }
            case < 78 when dirs.Count < 18:
            {
                var rel = Under(PickDir(), $"d{step}");
                Directory.CreateDirectory(Full(Local, rel));
                dirs.Add(rel);
                Mark(rel);
                return "新建目录";
            }
            case < 84 when dirs.Count > 6 && dirs.Any(d => d.Length > 0 && Leaf(d) && EmptyDir(d)):
            {
                var rel = Pick(dirs, d => d.Length > 0 && Leaf(d) && EmptyDir(d));
                Directory.Delete(Full(Local, rel));
                dirs.Remove(rel);
                Mark(rel);
                return "删除空目录";
            }
            case < 92 when dirs.Any(d => d.Contains('/') && Leaf(d)):
            {
                var rel = Pick(dirs, d => d.Contains('/') && Leaf(d));
                var to = Under(Parent(rel), $"rd{step}");
                Directory.Move(Full(Local, rel), Full(Local, to));
                dirs.Remove(rel);
                dirs.Add(to);
                for (var i = 0; i < files.Count; i++)
                    if (files[i].StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase))
                        files[i] = to + files[i][rel.Length..];
                Mark(rel);   // 目录改名：旧父目录 + 新父目录，子树整棵重扫
                Mark(to);
                return "目录改名";
            }
            case < 95 when dirs.Count < 12:
            {
                var rel = Under(PickDir(), $"t{step}");
                Directory.CreateDirectory(Full(Local, rel));
                Directory.CreateDirectory(Full(Local, rel + "/in"));
                dirs.Add(rel);
                dirs.Add(rel + "/in");
                var f1 = $"{rel}/in/f{step}.txt";
                File.WriteAllText(Full(Local, f1), $"tree-{step}");
                files.Add(f1);
                Mark(rel);
                Mark(rel + "/in");
                Mark(f1);
                return "新建子树";
            }
            default:
                FullPublish(store, Local, filter);   // 周期性全量（模拟对账发布快照）
                return "周期性全量";
        }
    }

    [Fact]
    public void 空树快照_仍是有效快照_增量正常工作()
    {
        try
        {
            Directory.CreateDirectory(Local);
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);   // 空树：0 条目
            File.WriteAllText(Full(Local, "first.txt"), "x");
            store.MarkDirtyByFullPath(Local, Full(Local, "first.txt"));
            var result = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(result);   // 空树≠无快照：不该回退
            Assert.True(result!.Entries.ContainsKey("first.txt"));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    private static void AssertSameAs(Dictionary<string, FileEntry> full, Dictionary<string, FileEntry> incremental)
    {
        var missing = full.Keys.Except(incremental.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var extra = incremental.Keys.Except(full.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"键集不一致：增量缺 {string.Join(",", missing.Take(5))} 多 {string.Join(",", extra.Take(5))}");
        foreach (var (key, expect) in full)
        {
            var got = incremental[key];
            Assert.True(got.IsDir == expect.IsDir && got.Size == expect.Size
                        && Math.Abs((got.MtimeUtc - expect.MtimeUtc).Ticks) <= TimeSpan.FromSeconds(1).Ticks,
                $"条目 {key} 元数据不一致：全量({expect.Size},{expect.MtimeUtc:O}) 增量({got.Size},{got.MtimeUtc:O})");
        }
    }

    [Fact]
    public void 无快照_回退全量()
    {
        try
        {
            Directory.CreateDirectory(Local);
            File.WriteAllText(Full(Local, "a.txt"), "x");
            var store = new ScanSnapshotStore();
            Assert.Null(store.TryScanSide(Local, _filter, CancellationToken.None, null));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 根标脏_回退全量()
    {
        try
        {
            Directory.CreateDirectory(Local);
            File.WriteAllText(Full(Local, "a.txt"), "x");
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);
            store.MarkAllDirty(Local);
            Assert.Null(store.TryScanSide(Local, _filter, CancellationToken.None, null));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 脏目录超过阈值_回退全量_少于阈值_正常增量()
    {
        try
        {
            Directory.CreateDirectory(Local);
            for (var i = 0; i < 220; i++)
            {
                Directory.CreateDirectory(Full(Local, $"d{i:000}"));
                File.WriteAllText(Full(Local, $"d{i:000}/a.txt"), "x");
            }
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);

            // 220 个脏目录 > max(200, 221/10) → 回退
            for (var i = 0; i < 220; i++)
                store.MarkDirtyByFullPath(Local, Full(Local, $"d{i:000}/a.txt"));
            Assert.Null(store.TryScanSide(Local, _filter, CancellationToken.None, null));

            // 清回 10 个 → 正常增量
            var store2 = new ScanSnapshotStore();
            FullPublish(store2, Local, _filter);
            for (var i = 0; i < 10; i++)
                store2.MarkDirtyByFullPath(Local, Full(Local, $"d{i:000}/a.txt"));
            var result = store2.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(result);
            Assert.Equal(10, result!.RescannedDirs);
            Assert.Equal(220, result.TotalDirs);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 目录消失_子树整棵移出_目录新建_子树整棵纳入()
    {
        try
        {
            Directory.CreateDirectory(Full(Local, "sub"));
            File.WriteAllText(Full(Local, "sub/a.txt"), "old");
            File.WriteAllText(Full(Local, "top.txt"), "t");
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);

            // 删除整个 sub 目录 → 标父目录（根）
            Directory.Delete(Full(Local, "sub"), recursive: true);
            store.MarkDirtyByFullPath(Local, Full(Local, "sub"));

            // 新建全新子树 → 标父目录（根）
            Directory.CreateDirectory(Full(Local, "new/deep"));
            File.WriteAllText(Full(Local, "new/deep/n.txt"), "new");

            var result = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(result);
            Assert.False(result!.Entries.ContainsKey("sub"));
            Assert.False(result.Entries.ContainsKey("sub/a.txt"));
            Assert.True(result.Entries.ContainsKey("new/deep/n.txt"));
            Assert.True(result.Entries.ContainsKey("top.txt"));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 排除规则_增量与全量同口径()
    {
        try
        {
            Directory.CreateDirectory(Local);
            Directory.CreateDirectory(Full(Local, "skipme"));
            File.WriteAllText(Full(Local, "skipme/x.txt"), "x");
            File.WriteAllText(Full(Local, "keep.txt"), "k");
            var filter = new ExcludeMatcher(["skipme"]);
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, filter);

            File.WriteAllText(Full(Local, "skipme/y.txt"), "y");
            store.MarkDirtyByFullPath(Local, Full(Local, "skipme/y.txt"));
            var result = store.TryScanSide(Local, filter, CancellationToken.None, null);
            Assert.NotNull(result);
            Assert.False(result!.Entries.Keys.Any(k => k.StartsWith("skipme", StringComparison.OrdinalIgnoreCase)));
            Assert.True(result.Entries.ContainsKey("keep.txt"));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 目录只剩被排除的内容_空壳与全量同口径_被丢弃()
    {
        // 全量扫描丢弃「子内容全被排除」的空壳目录；重扫必须同口径——无条件补回目录条目会让
        // 增量快照比全量多出一个目录，下一轮比对把它当成这一侧多出来的目录同步给对端
        try
        {
            Directory.CreateDirectory(Full(Local, "docs/other"));
            File.WriteAllText(Full(Local, "docs/other/keep.txt"), "k");
            File.WriteAllText(Full(Local, "docs/other/skip.txt"), "s");
            File.WriteAllText(Full(Local, "docs/a.txt"), "a");
            var filter = new ExcludeMatcher(["skip*"]);
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, filter);

            File.Delete(Full(Local, "docs/other/keep.txt"));   // other 里只剩被排除的 skip.txt → 空壳
            store.MarkDirtyByFullPath(Local, Full(Local, "docs/other/keep.txt"));

            var result = store.TryScanSide(Local, filter, CancellationToken.None, null);
            Assert.NotNull(result);
            var full = TreeScanner.Scan(Local, filter);
            Assert.False(full.ContainsKey("docs/other"));
            Assert.False(result!.Entries.ContainsKey("docs/other"), "空壳目录必须与全量一样被丢弃");
            AssertSameAs(full, result.Entries);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    // ---------- 不可读目录 × 增量（总纲点名的高风险交互） ----------

    private static string Account => $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static bool RunIcacls(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("icacls.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        p!.WaitForExit();
        return p.ExitCode == 0;
    }

    /// <summary>对目录拒绝当前用户的全部访问。失败时返回 false（测试跳过：不制造假失败）。
    /// 目录是当前用户建的（所有者隐含读写 DACL 的权利），finally 里一定能解除。</summary>
    private static bool DenyAccess(string dir) => RunIcacls($"\"{dir}\" /deny \"{Account}:(OI)(CI)F\"");
    private static void AllowAccess(string dir) => RunIcacls($"\"{dir}\" /remove:d \"{Account}\"");

    [Fact]
    public void 重扫时子目录读不出来_上报并保持脏_子树移出快照与全量同口径()
    {
        try
        {
            Directory.CreateDirectory(Full(Local, "docs/denied"));
            File.WriteAllText(Full(Local, "docs/denied/x.txt"), "x");
            File.WriteAllText(Full(Local, "docs/a.txt"), "a");
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);

            var denied = Full(Local, "docs/denied");
            if (!DenyAccess(denied)) return;
            try
            {
                File.WriteAllText(Full(Local, "docs/a.txt"), "a2");
                store.MarkDirtyByFullPath(Local, Full(Local, "docs/a.txt"));
                var reported = new List<string>();
                var result = store.TryScanSide(Local, _filter, CancellationToken.None, (rel, _) => reported.Add(rel));
                Assert.NotNull(result);   // 子目录读不出来 ≠ 回退全量：其余目录照常增量
                Assert.Contains("docs/denied", reported);
                Assert.Contains("docs/denied", store.DirtyForTest(Local));   // 保持脏：下一轮再试
                AssertSameAs(TreeScanner.Scan(Local, _filter), result!.Entries);   // 与全量逐条目一致（通道据此按「未知」保护）
            }
            finally { AllowAccess(denied); }

            // 解除后：保持脏的目录被重新纳入，与全量一致
            var after = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(after);
            Assert.DoesNotContain("docs/denied", store.DirtyForTest(Local));
            Assert.True(after!.Entries.ContainsKey("docs/denied/x.txt"));
            AssertSameAs(TreeScanner.Scan(Local, _filter), after.Entries);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 脏目录自己读不出来_上报并保持脏_不回退全量()
    {
        // docs 整体被拒绝访问，而它自己就是脏目录。旧实现在这里整轮回退全量——只要有一个目录一直
        // 读不出来，之后每一轮事件通道都是全量（增量等于被永久关闭）
        try
        {
            Directory.CreateDirectory(Full(Local, "docs"));
            File.WriteAllText(Full(Local, "docs/a.txt"), "a");
            Directory.CreateDirectory(Full(Local, "other"));
            File.WriteAllText(Full(Local, "other/b.txt"), "b");
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);

            var denied = Full(Local, "docs");
            if (!DenyAccess(denied)) return;
            try
            {
                File.WriteAllText(Full(Local, "other/b.txt"), "b2");
                store.MarkDirtyByFullPath(Local, Full(Local, "other/b.txt"));
                store.MarkDirtyByFullPath(Local, Full(Local, "docs/a.txt"));
                var reported = new List<string>();
                var result = store.TryScanSide(Local, _filter, CancellationToken.None, (rel, _) => reported.Add(rel));
                Assert.NotNull(result);
                Assert.Contains("docs", reported);
                Assert.Contains("docs", store.DirtyForTest(Local));
                Assert.True(result!.Entries.ContainsKey("docs/a.txt"), "读不出来的目录不是「已删除」：旧条目原样留着，通道按未知保护");
                Assert.Equal(2, result.Entries["other/b.txt"].Size);   // 其余目录照常重扫（b2 两个字节）
                var rescanned = store.TryScanSide(Local, _filter, CancellationToken.None, null);
                Assert.NotNull(rescanned);   // 仍读不出来也仍是增量，不回退
                Assert.Contains("docs", store.DirtyForTest(Local));
            }
            finally { AllowAccess(denied); }

            var after = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(after);
            Assert.DoesNotContain("docs", store.DirtyForTest(Local));
            AssertSameAs(TreeScanner.Scan(Local, _filter), after!.Entries);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 目录现状判定_是目录_被文件顶替_确实不存在()
    {
        // StatDir 是「目录消失」与「读不出来」的分流点：Directory.Exists 把「没有权限」也报成 false，
        // 直接拿它当「已消失」会把整棵子树移出快照、比对器再把它当成这一侧删除传播到对端。
        // （读不出来那一格由上面两条 ACL 测试覆盖）
        try
        {
            Directory.CreateDirectory(Full(Local, "docs"));
            File.WriteAllText(Full(Local, "afile"), "x");
            Assert.Equal("dir", ScanSnapshotStore.ProbeDirStateForTest(Full(Local, "docs")));
            Assert.Equal("file", ScanSnapshotStore.ProbeDirStateForTest(Full(Local, "afile")));
            Assert.Equal("missing", ScanSnapshotStore.ProbeDirStateForTest(Full(Local, "nope")));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    // ---------- 没做完的工作必须在下一轮增量里被回访（v2.0.1） ----------

    [Fact]
    public void 全量扫描时读不出来的目录_之后每轮增量通道都继续上报_恢复可读后当轮重扫补齐()
    {
        // v2.0.0：全量扫描上报的「读不了的目录」不进脏集合 → 之后的增量通道不回访 → 这个目录从清单里消失、
        // 重试解除武装、界面显示一切正常，实际要等下一次对账（增量开启时最长 15 分钟）才重新出现
        var remote = Path.Combine(_root, "R");
        try
        {
            Directory.CreateDirectory(Full(Local, "docs"));
            Directory.CreateDirectory(Full(Local, "denied"));
            Directory.CreateDirectory(Full(Local, "other"));
            File.WriteAllText(Full(Local, "docs/a.txt"), "a");
            File.WriteAllText(Full(Local, "denied/x.txt"), "x");
            File.WriteAllText(Full(Local, "other/b.txt"), "b");
            Directory.CreateDirectory(remote);
            using var store = new SqliteStateStore(Path.Combine(_root, "state.db"));
            var snaps = new ScanSnapshotStore();
            var denied = Full(Local, "denied");
            if (!DenyAccess(denied)) return;
            try
            {
                var first = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                    new SyncPassOptions { Incremental = snaps });   // 还没有快照 → 全量
                Assert.Single(first.ScanErrors);
                Assert.False(File.Exists(Full(remote, "denied/x.txt")));

                File.WriteAllText(Full(Local, "other/b.txt"), "b2-longer");
                snaps.MarkDirtyByFullPath(Local, Full(Local, "other/b.txt"));
                var inc = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                    new SyncPassOptions { Incremental = snaps });
                Assert.NotNull(inc.ScanNote);   // 仍是增量：没有为此回退全量
                Assert.Contains(inc.ScanErrors, e => e.RelPath == "denied");   // 仍在上报：清单不丢
                Assert.False(File.Exists(Full(remote, "denied/x.txt")));        // 读不了期间其下路径照旧不动

                AllowAccess(denied);
                File.WriteAllText(Full(Local, "docs/a.txt"), "a2-longer");
                snaps.MarkDirtyByFullPath(Local, Full(Local, "docs/a.txt"));
                var recovered = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                    new SyncPassOptions { Incremental = snaps });
                Assert.Empty(recovered.ScanErrors);
                Assert.Equal("x", File.ReadAllText(Full(remote, "denied/x.txt")));   // 恢复可读：当轮重扫补齐
            }
            finally { AllowAccess(denied); }
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 失败的动作_之后每轮增量通道都重试_不被无关变动挤掉()
    {
        // v2.0.0：失败的动作所在目录不再脏 → 下一轮无关变动触发的增量通道不碰它、本轮「零失败」——
        // 待重试清单被清空、退避重试解除武装，被占用的文件要等下一次对账才补上
        var remote = Path.Combine(_root, "R");
        try
        {
            Directory.CreateDirectory(Full(Local, "docs"));
            Directory.CreateDirectory(Full(Local, "other"));
            File.WriteAllText(Full(Local, "docs/target.txt"), "v1");
            File.WriteAllText(Full(Local, "other/b.txt"), "b");
            Directory.CreateDirectory(remote);
            using var store = new SqliteStateStore(Path.Combine(_root, "state.db"));
            var snaps = new ScanSnapshotStore();
            var first = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                new SyncPassOptions { Incremental = snaps });
            Assert.Empty(first.Failures);
            Assert.Equal("v1", File.ReadAllText(Full(remote, "docs/target.txt")));

            using (File.Open(Full(remote, "docs/target.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                File.WriteAllText(Full(Local, "docs/target.txt"), "v2-longer");
                snaps.MarkDirtyByFullPath(Local, Full(Local, "docs/target.txt"));
                var failed = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                    new SyncPassOptions { Incremental = snaps });
                Assert.Contains(failed.Failures, f => f.Action.RelPath == "docs/target.txt");

                File.WriteAllText(Full(Local, "other/b.txt"), "b2-longer");   // 无关变动触发下一轮增量
                snaps.MarkDirtyByFullPath(Local, Full(Local, "other/b.txt"));
                var next = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                    new SyncPassOptions { Incremental = snaps });
                Assert.NotNull(next.ScanNote);   // 仍是增量
                Assert.Contains(next.Failures, f => f.Action.RelPath == "docs/target.txt");   // 仍在重试、仍在上报
                Assert.Equal("b2-longer", File.ReadAllText(Full(remote, "other/b.txt")));      // 其余照常
            }

            File.WriteAllText(Full(Local, "other/b.txt"), "b3-longer");
            snaps.MarkDirtyByFullPath(Local, Full(Local, "other/b.txt"));
            var done = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                new SyncPassOptions { Incremental = snaps });
            Assert.Empty(done.Failures);
            Assert.Equal("v2-longer", File.ReadAllText(Full(remote, "docs/target.txt")));   // 解除占用后补上
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 重扫期间到达的标脏_提交时不被冲掉_下一轮增量重扫()
    {
        // 旧实现在整轮开始时抄一份脏名单、提交时按这份名单整批移除：某个目录扫完之后才到达的事件
        // 给它补的标记，会随提交一起被抹掉——变动不在快照里、目录也不脏，只能等下一次对账
        //（重扫持续越久窗口越大：大批写入后的重扫、网络盘上逐目录几十毫秒）
        try
        {
            Directory.CreateDirectory(Full(Local, "docs"));
            Directory.CreateDirectory(Full(Local, "other"));
            File.WriteAllText(Full(Local, "docs/a.txt"), "a");
            File.WriteAllText(Full(Local, "other/b.txt"), "b");
            var store = new ScanSnapshotStore();
            FullPublish(store, Local, _filter);
            store.MarkDirtyByFullPath(Local, Full(Local, "docs/a.txt"));
            store.MarkDirtyByFullPath(Local, Full(Local, "other/b.txt"));

            store.AfterDirScannedForTest = dir =>
            {
                if (dir != "docs") return;
                // docs 已扫完、整轮未提交：用户此刻又改了 docs 里的文件，事件线程标脏
                File.WriteAllText(Full(Local, "docs/a.txt"), "a2-longer");
                store.MarkDirtyByFullPath(Local, Full(Local, "docs/a.txt"));
            };
            var first = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(first);
            Assert.Contains("docs", store.DirtyForTest(Local));   // 扫描期间补的标记必须活过提交

            store.AfterDirScannedForTest = null;   // 之后的扫描不再有新事件
            var next = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(next);
            Assert.Equal(9, next!.Entries["docs/a.txt"].Size);   // 下一轮增量读到现状
            Assert.DoesNotContain("docs", store.DirtyForTest(Local));
            AssertSameAs(TreeScanner.Scan(Local, _filter), next.Entries);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    /// <summary>性能门禁的分阶段打点（只供诊断输出）：借引擎已有的阶段进度事件打时间戳——
    /// 扫描结束 → 比对开始 → 第一个执行事件，把一轮通道切成「扫描 / 裁剪范围 / 哈希裁决与比对 / 执行落盘」四段。</summary>
    private sealed class PhaseProbe : IProgress<DataSys.Core.Exec.SyncPassProgress>
    {
        private readonly object _gate = new();
        private readonly List<(string Mark, long Ms)> _marks = [];
        private long _start;

        public void Start() => _start = Stopwatch.GetTimestamp();

        public void Report(DataSys.Core.Exec.SyncPassProgress value)
        {
            var ms = (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            var mark = value.Phase.ToString();
            lock (_gate) _marks.Add((mark, ms));
        }

        public string Report()
        {
            lock (_gate)
                return string.Join(" → ", _marks.Select(m => $"{m.Mark}@{m.Ms}ms"));
        }
    }

    /// <summary>性能门禁（环境变量 DATASYS_PERF=1 时才跑，总纲 S3 测试 6）：大树改 1 个文件，
    /// 增量「扫描 + 比对」的耗时不超过全量的 5%；增量通道的内存分配不超过全量通道的 25%。
    /// 规模由 DATASYS_PERF_ENTRIES 指定（默认 2 万，建树要数十秒）；设为 20 万即总纲 §6 的验收口径
    /// （「20 万条目级、事件通道 1 秒以内」），此时追加 1 秒的绝对上限断言</summary>
    [Fact]
    public void 性能门禁_大树改一个_增量远快于全量()
    {
        if (Environment.GetEnvironmentVariable("DATASYS_PERF") != "1")
            return;   // 日常全量不跑：建 2 万文件要数十秒
        var entries = int.TryParse(Environment.GetEnvironmentVariable("DATASYS_PERF_ENTRIES"), out var n) && n >= 20000
            ? n : 20000;
        var dirs = entries / 100;   // 每个目录 100 个文件
        var remote = Path.Combine(_root, "R");
        try
        {
            Directory.CreateDirectory(Local);
            Directory.CreateDirectory(remote);
            for (var d = 0; d < dirs; d++)
            {
                var dir = Full(Local, $"d{d:0000}");
                Directory.CreateDirectory(dir);
                for (var f = 0; f < 100; f++)
                    File.WriteAllText(Path.Combine(dir, $"f{f:000}.txt"), $"content-{d}-{f}");
            }
            using var store = new CachedStateStore(new SqliteStateStore(Path.Combine(_root, "state.db")));
            var snaps = new ScanSnapshotStore();

            // 首轮全量把整棵树同步到远程（基线建立；快照发布在动作之前——照 runner 的做法给写过的目录标脏）
            var first = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                new SyncPassOptions { Incremental = snaps, ForceFullScan = true, VerifyAfterCopy = false });
            Assert.Equal(entries, first.Copied);
            SyncTaskRunner.MarkWrittenDirty(snaps, Local, remote, first.AffectedFiles);

            // —— 全量通道（对账口径）：整树扫描 + 全量比对 ——
            File.WriteAllText(Full(Local, "d0010/f050.txt"), "modified-full");
            SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                new SyncPassOptions { Incremental = snaps, ForceFullScan = true, VerifyAfterCopy = false });
            File.WriteAllText(Full(Local, "d0020/f050.txt"), "modified-full-2-longer");
            var swFull = Stopwatch.StartNew();
            var allocFull = GC.GetTotalAllocatedBytes(precise: false);
            var full2 = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                new SyncPassOptions { Incremental = snaps, ForceFullScan = true, VerifyAfterCopy = false });
            allocFull = GC.GetTotalAllocatedBytes(precise: false) - allocFull;
            swFull.Stop();
            SyncTaskRunner.MarkWrittenDirty(snaps, Local, remote, full2.AffectedFiles);

            // —— 增量通道（事件口径）：只重扫脏目录 + 范围比对 + 执行 ——
            // 先预热一轮不计时（基线的目录索引在这一轮才建，一次性），再连测 5 轮取中位数：
            // 单次测量会被恰好落在窗口里的 GC 打断（前一步的全量通道刚分配了上百 MB）
            File.WriteAllText(Full(Local, "d0050/f050.txt"), "warm-up");
            snaps.MarkDirtyByFullPath(Local, Full(Local, "d0050/f050.txt"));
            var warm = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                new SyncPassOptions { Incremental = snaps, ForceFullScan = false, VerifyAfterCopy = false });
            SyncTaskRunner.MarkWrittenDirty(snaps, Local, remote, warm.AffectedFiles);

            var incrTimes = new List<long>();
            var incrAllocs = new List<long>();
            var probes = new List<PhaseProbe>();   // 按阶段打点：扫描 / 裁剪范围 / 哈希裁决+比对 / 执行落盘
            var gcBefore = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);
            for (var i = 0; i < 5; i++)
            {
                var rel = $"d00{30 + i:00}/f050.txt";
                File.WriteAllText(Full(Local, rel), $"modified-incr-{i}-longer-content");   // 长度与基线不同（避开 2 秒容差）
                snaps.MarkDirtyByFullPath(Local, Full(Local, rel));
                var probe = new PhaseProbe();
                probe.Start();
                var sw = Stopwatch.StartNew();
                var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
                var r = SyncPass.Run(SyncMode.ToRemote, Local, remote, store, _filter,
                    new SyncPassOptions { Incremental = snaps, ForceFullScan = false, VerifyAfterCopy = false, Progress = probe });
                incrAllocs.Add(GC.GetTotalAllocatedBytes(precise: false) - allocBefore);
                sw.Stop();
                Assert.NotNull(r.ScanNote);
                Assert.Equal(1, r.Copied);
                SyncTaskRunner.MarkWrittenDirty(snaps, Local, remote, r.AffectedFiles);   // 与 runner 收尾同口径
                incrTimes.Add(sw.ElapsedMilliseconds);
                probes.Add(probe);
            }
            var gcDuring = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2) - gcBefore;
            var medianIndex = Enumerable.Range(0, incrTimes.Count).OrderBy(i => incrTimes[i]).ToList()[incrTimes.Count / 2];
            var incrMs = incrTimes[medianIndex];
            var allocIncr = incrAllocs[medianIndex];
            Assert.Equal("modified-incr-4-longer-content", File.ReadAllText(Full(remote, "d0034/f050.txt")));

            // 扫描单口径（原有断言保留）：TryScanSide vs TreeScanner.Scan
            snaps.MarkDirtyByFullPath(Local, Full(Local, "d0040/f050.txt"));
            File.WriteAllText(Full(Local, "d0040/f050.txt"), "x");
            var swScanIncr = Stopwatch.StartNew();
            var scan = snaps.TryScanSide(Local, _filter, CancellationToken.None, null);
            swScanIncr.Stop();
            var swScanFull = Stopwatch.StartNew();
            var fullScan = TreeScanner.Scan(Local, _filter);
            swScanFull.Stop();
            Assert.NotNull(scan);
            Assert.Equal(fullScan.Count, scan!.Entries.Count);

            // 先把全部实测数字写出来再断言：任何一条不达标都能看到完整的数据
            var fullMs = swFull.ElapsedMilliseconds;
            _output.WriteLine($"PERF {entries} 条目改一个：全量通道 {fullMs}ms / 分配 {allocFull / 1024.0:F0} KB；" +
                              $"增量通道 {incrMs}ms（5 轮中位数，各轮 {string.Join("/", incrTimes)}ms，期间 GC {gcDuring} 次）/" +
                              $" 分配 {allocIncr / 1024.0:F0} KB（{100.0 * incrMs / Math.Max(1, fullMs):F1}%）；" +
                              $"增量扫描 {swScanIncr.ElapsedMilliseconds}ms vs 全量扫描 {swScanFull.ElapsedMilliseconds}ms");
            _output.WriteLine($"PERF 增量通道分阶段（中位数那一轮）：{probes[medianIndex].Report()}");
            Assert.True(swScanIncr.ElapsedMilliseconds <= Math.Max(5, swScanFull.ElapsedMilliseconds * 0.05),
                $"增量扫描 {swScanIncr.ElapsedMilliseconds}ms 应 ≤ 全量扫描的 5%（全量 {swScanFull.ElapsedMilliseconds}ms）");
            Assert.True(incrMs <= Math.Max(50, fullMs * 0.05),
                $"增量通道（扫描+比对+执行）{incrMs}ms 应 ≤ 全量通道的 5%（全量 {fullMs}ms；各轮 {string.Join("/", incrTimes)}ms）");
            Assert.True(allocIncr <= Math.Max(4L << 20, allocFull * 0.25),
                $"增量通道分配 {allocIncr / 1024 / 1024} MB 应 ≤ 全量通道的 25%（全量 {allocFull / 1024 / 1024} MB）");
            if (entries >= 200000)
                Assert.True(incrMs < 1000,
                    $"总纲 §6：20 万条目级的事件通道应在 1 秒以内（实测 {incrMs}ms）");
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }
}
