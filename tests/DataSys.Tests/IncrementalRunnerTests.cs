using DataSys.App;
using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using SyncMode = DataSys.Core.Model.SyncMode;

namespace DataSys.Tests;

/// <summary>
/// v2.0.0 S3 阶段一（runner 级）：IncrementalSync 开启时，事件触发的通道显示
/// 「增量：重扫 N/M 个目录」，手动/首轮通道为全量（无说明）。回退时说明也不出现（产出同构）。
/// v2.0.1（v2.0.0 发布后代码评估的整改）：真实监听事件驱动下的单侧子目录回归、
/// 「两侧监听都被证明可用」才走增量、改名事件标旧父目录、监听出错/通道异常后的快照处理。
/// </summary>
[Collection("ui-serial")]
public class IncrementalRunnerTests
{
    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 20000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }

    private static string NewRoot(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-incr-run-{tag}-{Guid.NewGuid():N}");

    [Fact]
    public void 两侧监听被证明可用才走增量_手动通道为全量()
    {
        var root = NewRoot("gate");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        // 两端预先一致：首轮全量没有任何写入，远程监听收不到事件 → 远程「未被证明可用」
        File.WriteAllText(Path.Combine(local, "seed.txt"), "s");
        File.WriteAllText(Path.Combine(remote, "seed.txt"), "s");
        TaskConfigStore.Save(Path.Combine(root, "tasks.json"),
        [
            new SyncTaskConfig("增量任务", SyncMode.Bidirectional, local, remote)
            {
                DebounceMs = 300,
                PollIntervalSec = 300,   // 监听可用时自适应下限也是 300s：测试窗口内不会有轮询掺进来
                IncrementalSync = true,
            },
        ]);
        var orchestrator = new SyncOrchestrator(Path.Combine(root, "tasks.json"), Path.Combine(root, "state"));
        try
        {
            var notes = new List<string?>();
            orchestrator.PassCompleted += (_, e) => { lock (notes) notes.Add(e.Summary.ScanNote); };

            orchestrator.StartAll();
            var runner = orchestrator.Find("增量任务")!;
            Assert.True(WaitUntil(() => notes.Count >= 1), "等待首轮通道");
            Assert.True(WaitUntil(() => runner.Status.State != SyncTaskState.Syncing));
            Assert.Null(notes[0]);                                   // 首轮：全量（无说明）
            Assert.False(runner.WatchersProvenAlive, "两端一致的首轮没有写入：远程监听还没被证明可用");

            // 远程未被证明可用：事件通道必须全量（它那一侧的快照等不到标脏）
            File.WriteAllText(Path.Combine(local, "a.txt"), "hello incremental");
            Assert.True(WaitUntil(() => notes.Count >= 2), "等待 a.txt 的事件通道");
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "a.txt"))), "a.txt 应同步到远程");
            Assert.True(WaitUntil(() => { lock (notes) return notes.Count >= 2 && notes[1] is null; }), "远程监听未被证明可用时事件通道应为全量");

            // a.txt 落到远程后远程监听收到引擎写入的事件 → 两侧都被证明可用 → 事件通道走增量
            Assert.True(WaitUntil(() => runner.WatchersProvenAlive), "等待两侧监听都被证明可用");
            File.WriteAllText(Path.Combine(local, "b.txt"), "now incremental");
            Assert.True(WaitUntil(() =>
            {
                lock (notes) return notes.Count >= 3;
            }), "等待 b.txt 的事件通道");
            string? third;
            lock (notes) third = notes[2];
            Assert.Contains("增量", third);

            // 手动触发 → 全量（无说明）
            var before = 0;
            lock (notes) before = notes.Count;
            runner.TriggerNow();
            Assert.True(WaitUntil(() => { lock (notes) return notes.Count >= before + 1; }), "等待手动通道");
            string? last;
            lock (notes) last = notes[^1];
            Assert.Null(last);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    /// <summary>v2.0.0 的 P0 回归：只有一侧的子目录变动时，旧实现把另一侧参与比对的条目取成空集——
    /// 双向模式删掉本侧未变的文件、单向模式整目录重拷并用旧版灌满历史库。真实监听事件驱动。</summary>
    [Theory]
    [InlineData(SyncMode.Bidirectional)]
    [InlineData(SyncMode.ToRemote)]
    public void 单侧子目录改一个文件_只同步该文件_不删不重拷(SyncMode mode)
    {
        var root = NewRoot("sub");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(Path.Combine(local, "docs"));
        Directory.CreateDirectory(remote);
        foreach (var name in new[] { "keep1.txt", "keep2.txt", "edit.txt" })
            File.WriteAllText(Path.Combine(local, "docs", name), name == "edit.txt" ? "v1" : $"content-of-{name}");
        TaskConfigStore.Save(Path.Combine(root, "tasks.json"),
        [
            new SyncTaskConfig("子目录任务", mode, local, remote)
            {
                DebounceMs = 300,
                PollIntervalSec = 300,
                IncrementalSync = true,
            },
        ]);
        var orchestrator = new SyncOrchestrator(Path.Combine(root, "tasks.json"), Path.Combine(root, "state"));
        try
        {
            var summaries = new List<SyncPassSummary>();
            orchestrator.PassCompleted += (_, e) => { lock (summaries) summaries.Add(e.Summary); };

            orchestrator.StartAll();
            var runner = orchestrator.Find("子目录任务")!;
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "docs", "edit.txt"))), "等待首轮同步 docs");
            Assert.True(WaitUntil(() => runner.Status.State != SyncTaskState.Syncing), "等待首轮结束");
            Assert.True(WaitUntil(() => runner.WatchersProvenAlive), "等待两侧监听都被证明可用（首轮写入了远程）");
            Thread.Sleep(400);   // 让首轮写入的尾随事件落定

            var passesBefore = 0;
            lock (summaries) passesBefore = summaries.Count;
            File.WriteAllText(Path.Combine(local, "docs", "edit.txt"), "v2-longer");   // 只动这一个文件
            Assert.True(WaitUntil(() =>
            {
                lock (summaries) return summaries.Count > passesBefore && summaries[^1].ScanNote is not null;
            }), "事件通道应走增量并给出说明");
            SyncPassSummary incremental;
            lock (summaries) incremental = summaries[^1];
            Assert.True(WaitUntil(() => runner.Status.State != SyncTaskState.Syncing), "等待增量通道结束");

            Assert.Equal(1, incremental.Copied);   // 只复制被改的那一个文件
            Assert.Equal(0, incremental.Deleted);
            Assert.Equal("v2-longer", File.ReadAllText(Path.Combine(remote, "docs", "edit.txt")));
            foreach (var name in new[] { "keep1.txt", "keep2.txt" })
            {
                Assert.True(File.Exists(Path.Combine(local, "docs", name)), $"本侧未变的 {name} 不得被删除");
                Assert.True(File.Exists(Path.Combine(remote, "docs", name)), $"对端的 {name} 不得被删除");
                Assert.Equal($"content-of-{name}", File.ReadAllText(Path.Combine(local, "docs", name)));
            }

            // 历史库里只应有 1 份存档：被改的 edit.txt 在对端的旧版（覆盖前照常存档）。
            // 旧实现的单向整目录重拷会给 keep1/keep2 也各存一份旧版
            var historyDir = Path.Combine(root, "state", "history", "子目录任务");
            Thread.Sleep(1500);   // 让可能的多余动作与回声尾流跑完
            var archived = Directory.Exists(historyDir)
                ? Directory.GetFiles(historyDir, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToArray()
                : [];
            Assert.True(archived.Length == 1 && archived[0].StartsWith("edit.", StringComparison.OrdinalIgnoreCase),
                $"历史库应只有 edit.txt 的一份旧版，实际：[{string.Join(", ", archived)}]");

            // 紧跟一轮全量（手动）：两端已一致，必须零动作
            var before = 0;
            lock (summaries) before = summaries.Count;
            runner.TriggerNow();
            Assert.True(WaitUntil(() => { lock (summaries) return summaries.Count >= before + 1; }), "等待手动全量");
            SyncPassSummary full;
            lock (summaries) full = summaries[^1];
            Assert.Null(full.ScanNote);
            Assert.Equal(0, full.Copied + full.Deleted + full.Renamed + full.Conflicts);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 改名事件_新旧父目录都标脏_普通事件只标父目录()
    {
        // 总纲标脏表：新建/修改/删除 → 父目录；文件/文件夹改名 → 旧父目录 + 新父目录
        var root = NewRoot("rename");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(Path.Combine(local, "other"));
        Directory.CreateDirectory(remote);
        using (var runner = new SyncTaskRunner(
                   new SyncTaskConfig("标脏任务", SyncMode.Bidirectional, local, remote) { IncrementalSync = true },
                   Path.Combine(root, "state.db")))
        {
            runner.RaiseFsEventForTest(isLocal: true,
                new FileSystemEventArgs(WatcherChangeTypes.Created, local, Path.Combine("docs", "new.txt")));
            Assert.Equal(["docs"], runner.DirtyDirsForTest(isLocal: true).Order(StringComparer.OrdinalIgnoreCase).ToArray());

            runner.RaiseFsEventForTest(isLocal: true,
                new RenamedEventArgs(WatcherChangeTypes.Renamed, local, Path.Combine("docs", "moved.txt"), Path.Combine("other", "old.txt")));
            Assert.Equal(["docs", "other"], runner.DirtyDirsForTest(isLocal: true).Order(StringComparer.OrdinalIgnoreCase).ToArray());
            Assert.Empty(runner.DirtyDirsForTest(isLocal: false));
        }
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public void 监听出错_两侧整体标脏_之后的通道回退全量()
    {
        var root = NewRoot("watcher");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        using (var runner = new SyncTaskRunner(
                   new SyncTaskConfig("监听任务", SyncMode.Bidirectional, local, remote) { IncrementalSync = true },
                   Path.Combine(root, "state.db")))
        {
            runner.RaiseWatcherErrorForTest();
            Assert.True(runner.RootDirtyForTest(isLocal: true), "监听出错后本地快照不可信");
            Assert.True(runner.RootDirtyForTest(isLocal: false), "监听出错后远程快照不可信");
        }
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public void 通道异常后_两端快照作废_下一次通道全量重建()
    {
        // 总纲回退条件：上一轮通道失败或被取消 → 丢弃快照
        var root = NewRoot("reset");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var failNext = false;
        void Publish(SyncPassOptions o)
        {
            o.Incremental?.BeginFullScan(local);
            o.Incremental?.PublishFull(local, TreeScanner.Scan(local, ExcludeMatcher.None));
            o.Incremental?.BeginFullScan(remote);
            o.Incremental?.PublishFull(remote, TreeScanner.Scan(remote, ExcludeMatcher.None));
        }
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("重建任务", SyncMode.Bidirectional, local, remote)
            {
                IncrementalSync = true,
                DebounceMs = 200,
                PollIntervalSec = 3600,
            },
            Path.Combine(root, "state.db"),
            passOverride: o =>
            {
                Publish(o);
                if (failNext)
                {
                    failNext = false;
                    throw new IOException("测试注入的通道异常");
                }
                return new SyncPassResult(0, 0, 0, 0, [], []) { ConflictDetails = [], Actions = [] };
            });
        try
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.LastSummary is not null), "等待首轮全量");
            Assert.True(runner.SnapshotPublishedForTest(isLocal: true), "首轮全量后本地快照已发布");
            Assert.True(runner.SnapshotPublishedForTest(isLocal: false), "首轮全量后远程快照已发布");

            failNext = true;
            runner.TriggerNow();
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Error), "注入异常后任务进入错误状态");
            Assert.False(runner.SnapshotPublishedForTest(isLocal: true), "通道异常后本地快照必须作废");
            Assert.False(runner.SnapshotPublishedForTest(isLocal: false), "通道异常后远程快照必须作废");
        }
        finally
        {
            runner.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 增量关闭时_事件通道也不出增量说明_也不标脏()
    {
        var root = NewRoot("off");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        TaskConfigStore.Save(Path.Combine(root, "tasks.json"),
        [
            new SyncTaskConfig("关增量任务", SyncMode.Bidirectional, local, remote)
            {
                DebounceMs = 300,
                PollIntervalSec = 300,
                IncrementalSync = false,   // 默认关
            },
        ]);
        var orchestrator = new SyncOrchestrator(Path.Combine(root, "tasks.json"), Path.Combine(root, "state"));
        try
        {
            orchestrator.StartAll();
            Assert.True(WaitUntil(() => orchestrator.Find("关增量任务")!.Status.LastSummary is not null), "等待首轮");
            File.WriteAllText(Path.Combine(local, "a.txt"), "x");
            Assert.True(WaitUntil(() => orchestrator.Find("关增量任务")!.Status.LastSummary?.Copied >= 1), "等待事件通道");
            Assert.Null(orchestrator.Find("关增量任务")!.Status.LastSummary!.ScanNote);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 增量关闭的任务_监听事件不在内存里累积脏目录()
    {
        // 增量关闭时快照不参与任何通道：标脏只会在内存里无限累积（脏目录集合只增不减）
        var root = NewRoot("noaccumulate");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        using (var runner = new SyncTaskRunner(
                   new SyncTaskConfig("累积任务", SyncMode.Bidirectional, local, remote),   // IncrementalSync = false
                   Path.Combine(root, "state.db")))
        {
            for (var i = 0; i < 50; i++)
                runner.RaiseFsEventForTest(isLocal: true, new FileSystemEventArgs(WatcherChangeTypes.Created, local, $"d{i}\\f.txt"));
            Assert.Empty(runner.DirtyDirsForTest(isLocal: true));
        }
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]   // 一侧监听未被证明可用
    [InlineData(true, false, true)]   // 任务没开增量
    [InlineData(false, true, true)]   // 不是纯事件触发
    public void 增量准入是纯函数_纯事件_开启增量_两侧监听有效(bool passRequested, bool incrementalSync, bool alive)
    {
        var expected = passRequested && incrementalSync && alive;
        Assert.Equal(expected, SyncTaskRunner.AllowIncrementalPass(passRequested,
            manualSync: false, pollDue: false, fullPassDue: false, incrementalSync, alive));
        Assert.False(SyncTaskRunner.AllowIncrementalPass(passRequested,
            manualSync: true, pollDue: false, fullPassDue: false, incrementalSync, alive));
        Assert.False(SyncTaskRunner.AllowIncrementalPass(passRequested,
            manualSync: false, pollDue: true, fullPassDue: false, incrementalSync, alive));
    }
}
