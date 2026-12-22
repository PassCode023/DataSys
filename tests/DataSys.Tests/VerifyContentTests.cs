using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Hashing;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>v2.0.0 S4：全量内容校验（仅手动触发）——发现「大小和修改时间都没变」的内容偏差并修复；
/// 一致文件补记基线哈希；读不了的按未校验清单上行；runner 手动触发出校验说明。</summary>
[Collection("ui-serial")]
public class VerifyContentTests
{
    private (string Root, string Local, string Remote, string Db) NewSandbox()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-verify-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        return (root, local, remote, Path.Combine(root, "state.db"));
    }

    private static void SetMtime(string path, DateTime utc) => File.SetLastWriteTimeUtc(path, utc);

    [Fact]
    public void 远端同长同时间戳内容漂移_校验以本地修复_基线带哈希()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "AAAA");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);   // 复制过去：基线带源哈希
            Assert.Equal("AAAA", File.ReadAllText(Path.Combine(remote, "a.txt")));
            Assert.NotNull(store.LoadBaseline()["a.txt"].Hash);

            // 远端被同长同时间戳改写：任何元数据比对都发现不了（正是校验要抓的偏差）
            File.WriteAllText(Path.Combine(remote, "a.txt"), "BBBB");
            SetMtime(Path.Combine(remote, "a.txt"), m);

            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });

            Assert.Equal("AAAA", File.ReadAllText(Path.Combine(remote, "a.txt")));   // 修复：基线哈希归属本地 → 以本地为准
            Assert.Contains(result.LogEntries, l => l.Contains("全量内容校验"));
            Assert.Contains(result.LogEntries, l => l.Contains("一致 0 个、修复 1 个、冲突 0 个"));   // v2.0.2：修复数不得被重复算进「一致」
            Assert.Contains("修复 1 个", result.ScanNote);
            Assert.Equal("AAAA", File.ReadAllText(Path.Combine(local, "a.txt")));   // 本地不受影响
            Assert.Equal(0, Directory.GetFiles(remote, "a.conflict-*.txt").Length);  // 基线能归属就不该产生冲突副本
            Assert.True(store.LoadBaseline()["a.txt"].Hash is not null, "修复后基线带哈希");
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 两端都漂移_双向按冲突规则时间相同本地保留()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "BASE");
            File.WriteAllText(Path.Combine(remote, "a.txt"), "BASE");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SetMtime(Path.Combine(remote, "a.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);

            File.WriteAllText(Path.Combine(local, "a.txt"), "LOCL");   // 同长
            File.WriteAllText(Path.Combine(remote, "a.txt"), "REMO");  // 同长
            SetMtime(Path.Combine(local, "a.txt"), m);
            SetMtime(Path.Combine(remote, "a.txt"), m);

            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });

            Assert.Equal("LOCL", File.ReadAllText(Path.Combine(remote, "a.txt")));   // 时间相同本地保留
            Assert.Equal("LOCL", File.ReadAllText(Path.Combine(local, "a.txt")));
            Assert.Equal(1, result.Conflicts);                                       // 远程旧版存冲突副本
            var copies = Directory.GetFiles(remote, "a.conflict-*.txt");
            Assert.Single(copies);
            Assert.Equal("REMO", File.ReadAllText(copies[0]));
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 一致文件_基线缺哈希时补记()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "SAME");
            File.WriteAllText(Path.Combine(remote, "a.txt"), "SAME");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SetMtime(Path.Combine(remote, "a.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);

            // 人工把基线哈希清掉（模拟旧版基线）
            var entry = store.LoadBaseline()["a.txt"] with { Hash = null };
            store.Upsert([entry]);
            Assert.Null(store.LoadBaseline()["a.txt"].Hash);

            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });

            Assert.Equal(FileHasher.HashFile(Path.Combine(local, "a.txt")), store.LoadBaseline()["a.txt"].Hash);
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 读不了的文件_按未校验上行_不修复()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "locked.txt"), "AAAA");
            File.WriteAllText(Path.Combine(remote, "locked.txt"), "BBBB");   // 内容漂移
            SetMtime(Path.Combine(local, "locked.txt"), m);
            SetMtime(Path.Combine(remote, "locked.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);
            File.WriteAllText(Path.Combine(remote, "locked.txt"), "BBBB");
            SetMtime(Path.Combine(remote, "locked.txt"), m);

            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions
                {
                    VerifyAllContent = true,
                    HashFile = (p, ct) => p.EndsWith("locked.txt") ? null : FileHasher.HashFile(p, ct),   // 注入：这个文件读不了
                });

            Assert.Contains("locked.txt", result.UnknownFiles);
            Assert.Equal("BBBB", File.ReadAllText(Path.Combine(remote, "locked.txt")));   // 未修复
            Assert.Contains("未校验", result.ScanNote);
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void runner_手动触发_摘要出现校验说明()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-verify-run-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var configPath = Path.Combine(root, "tasks.json");
        TaskConfigStore.Save(configPath, [new SyncTaskConfig("校验任务", SyncMode.Bidirectional, local, remote)
        {
            DebounceMs = 300,
            PollIntervalSec = 300,
        }]);
        var orchestrator = new SyncOrchestrator(configPath, Path.Combine(root, "state"),
            new DataSys.Core.Logging.FileSyncLogger(Path.Combine(root, "logs")));
        try
        {
            orchestrator.StartAll();
            File.WriteAllText(Path.Combine(local, "a.txt"), "hello");
            var runner = orchestrator.Find("校验任务")!;
            Assert.True(WaitUntil(() => runner.Status.LastSummary?.Copied >= 1), "等待首轮");

            Assert.True(runner.TryVerifyContentNow(), "校验请求应被接受");
            Assert.True(
                WaitUntil(() => runner.Status.LastSummary?.ScanNote?.Contains("全量内容校验") == true
                             && runner.Status.State == SyncTaskState.Idle),
                $"等待校验通道完成；当前 State={runner.Status.State} ScanNote={runner.Status.LastSummary?.ScanNote} " +
                $"完成时刻={runner.Status.LastSummary?.CompletedAtUtc:HH:mm:ss.fff} 已启动={DateTime.Now:HH:mm:ss.fff} " +
                $"Live完成时刻={runner.Status.Live?.PassEndedUtc:HH:mm:ss.fff} " +
                $"LogTail=[{string.Join(" | ", runner.Status.LastSummary?.LogEntries.TakeLast(3) ?? [])}] " +
                $"引擎日志=[{string.Join(" | ", File.Exists(Path.Combine(root, "logs", $"sync-{DateTime.Now:yyyyMMdd}.log"))
                    ? File.ReadAllLines(Path.Combine(root, "logs", $"sync-{DateTime.Now:yyyyMMdd}.log"))
                    : ["(无日志文件)"])}]");
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ---------- v2.0.1：发布后代码评估补齐的判定行与交互 ----------

    [Fact]
    public void 本地漂移_基线归属远程_校验以远程修复()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "AAAA");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);

            File.WriteAllText(Path.Combine(local, "a.txt"), "BBBB");   // 本地被同长同时间戳改写
            SetMtime(Path.Combine(local, "a.txt"), m);

            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });

            Assert.Equal("AAAA", File.ReadAllText(Path.Combine(local, "a.txt")));   // 基线哈希归属远程 → 以远程为准
            Assert.Equal("AAAA", File.ReadAllText(Path.Combine(remote, "a.txt")));
            Assert.Contains("修复 1 个", result.ScanNote);
            Assert.Equal(0, result.Conflicts);
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(SyncMode.ToRemote)]
    [InlineData(SyncMode.ToLocal)]
    public void 单向模式_校验以源端为准(SyncMode mode)
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "SAME");
            File.WriteAllText(Path.Combine(remote, "a.txt"), "SAME");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SetMtime(Path.Combine(remote, "a.txt"), m);
            SyncPass.Run(mode, local, remote, store, ExcludeMatcher.None);

            var source = mode == SyncMode.ToRemote ? local : remote;
            var target = mode == SyncMode.ToRemote ? remote : local;
            File.WriteAllText(Path.Combine(source, "a.txt"), "SRC!");    // 源端漂移
            File.WriteAllText(Path.Combine(target, "a.txt"), "DST!");    // 目标端也漂移（基线两边都对不上）
            SetMtime(Path.Combine(source, "a.txt"), m);
            SetMtime(Path.Combine(target, "a.txt"), m);

            var result = SyncPass.Run(mode, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });

            Assert.Equal("SRC!", File.ReadAllText(Path.Combine(target, "a.txt")));   // 单向：源端权威
            Assert.Equal("SRC!", File.ReadAllText(Path.Combine(source, "a.txt")));
            Assert.Equal(0, result.Conflicts);                                     // 单向不产生冲突副本
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 修复之后再校验一次_没有任何改动()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "AAAA");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);
            File.WriteAllText(Path.Combine(remote, "a.txt"), "BBBB");
            SetMtime(Path.Combine(remote, "a.txt"), m);

            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });
            var targetMtime = File.GetLastWriteTimeUtc(Path.Combine(remote, "a.txt"));

            var again = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true });

            Assert.Equal(0, again.Copied + again.Deleted + again.Renamed + again.Conflicts);
            Assert.Equal(0, again.Failures.Count);
            Assert.Contains("修复 0 个", again.ScanNote);
            Assert.Equal(targetMtime, File.GetLastWriteTimeUtc(Path.Combine(remote, "a.txt")));   // 没被重写
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 校验途中取消_抛出取消异常_两端原样不留半截()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "AAAA");
            File.WriteAllText(Path.Combine(local, "b.txt"), "CCCC");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SetMtime(Path.Combine(local, "b.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);
            File.WriteAllText(Path.Combine(remote, "a.txt"), "BBBB");
            File.WriteAllText(Path.Combine(remote, "b.txt"), "DDDD");
            SetMtime(Path.Combine(remote, "a.txt"), m);
            SetMtime(Path.Combine(remote, "b.txt"), m);

            using var cts = new CancellationTokenSource();
            var calls = 0;
            Assert.Throws<OperationCanceledException>(() => SyncPass.Run(SyncMode.Bidirectional, local, remote, store,
                ExcludeMatcher.None, new SyncPassOptions
                {
                    VerifyAllContent = true,
                    Cancel = cts.Token,
                    // 第一个文件读完两端的哈希后取消：下一个候选开始前必须停下，修复动作一个都不执行
                    HashFile = (p, ct) =>
                    {
                        var hash = FileHasher.HashFile(p, ct);
                        if (++calls == 2) cts.Cancel();
                        return hash;
                    },
                }));

            Assert.Equal("BBBB", File.ReadAllText(Path.Combine(remote, "a.txt")));   // 未修复、未截断
            Assert.Equal("DDDD", File.ReadAllText(Path.Combine(remote, "b.txt")));
            Assert.Equal(0, Directory.GetFiles(remote, "*.datasync-tmp").Length);   // 不留临时文件
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 修复前存档失败_按S2a阻断_目标保持原样_失败原因可见()
    {
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        var historyRoot = Path.Combine(root, "history");
        Directory.CreateDirectory(historyRoot);
        File.WriteAllText(Path.Combine(historyRoot, "state"), "blocker");   // 占位文件挡住任务历史目录（与 HistoryBlockingTests 同一手法）
        var history = new DataSys.Core.History.HistoryStore(historyRoot, "state");
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "a.txt"), "AAAA");
            SetMtime(Path.Combine(local, "a.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);
            File.WriteAllText(Path.Combine(remote, "a.txt"), "BBBB");
            SetMtime(Path.Combine(remote, "a.txt"), m);

            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions { VerifyAllContent = true, History = history });

            Assert.Equal("BBBB", File.ReadAllText(Path.Combine(remote, "a.txt")));   // 旧版存不了就不覆盖
            Assert.Contains(result.Failures, f => f.Reason.Contains("历史存档失败"));
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 常规通道里暂时读不了的文件_校验后仍在未知清单里()
    {
        // 旧实现用校验阶段的清单覆盖了常规通道的清单：这些文件从详情面板与待重试计数里消失
        var (root, local, remote, db) = NewSandbox();
        var store = new CachedStateStore(new SqliteStateStore(db));
        try
        {
            var m = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(local, "x.txt"), "AAAA");
            SetMtime(Path.Combine(local, "x.txt"), m);
            SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None);   // 基线带哈希
            File.WriteAllText(Path.Combine(local, "x.txt"), "BBBB");   // 同长、时间戳超出容差 → 哈希裁决候选
            SetMtime(Path.Combine(local, "x.txt"), m.AddMinutes(5));

            var calls = 0;
            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store, ExcludeMatcher.None,
                new SyncPassOptions
                {
                    VerifyAllContent = true,
                    HashFile = (p, ct) => ++calls == 1 ? null : FileHasher.HashFile(p, ct),   // 常规阶段第一次读：读不了
                });

            Assert.Contains("x.txt", result.UnknownFiles);           // 常规通道的未知文件必须保留
            Assert.Equal(1, result.UnknownFileCount);
            Assert.Equal("BBBB", File.ReadAllText(Path.Combine(local, "x.txt")));   // 本地原样
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static SyncPassResult EmptyPass(string? note = null)
        => new(0, 0, 0, 0, [], []) { ConflictDetails = [], Actions = [], ScanNote = note };

    [Fact]
    public void runner_校验请求与其他触发撞拍_不被丢弃_随后照常执行()
    {
        // v2.0.1 的缺陷：通道循环里 _verifyDue 被无条件清零——校验请求只要和事件/手动/轮询/重试撞在同一拍，
        // 用户点了按钮却什么都不会发生（TryVerifyContentNow 还返回了 true）
        var root = Path.Combine(Path.GetTempPath(), $"datasync-verify-mix-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        using var gate = new ManualResetEventSlim(false);
        var blockNext = false;
        var notes = new List<string?>();
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("撞拍任务", SyncMode.Bidirectional, local, remote) { DebounceMs = 200, PollIntervalSec = 3600 },
            Path.Combine(root, "state.db"),
            passOverride: o =>
            {
                if (o.VerifyAllContent) return EmptyPass("全量内容校验：0 个候选，修复 0 个");
                if (blockNext)
                {
                    blockNext = false;
                    gate.Wait(TimeSpan.FromSeconds(10));   // 模拟一轮正在执行的普通通道
                }
                return EmptyPass();
            });
        runner.PassCompleted += (_, e) => { lock (notes) notes.Add(e.Summary.ScanNote); };
        try
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.LastSummary is not null), "等待首轮");

            blockNext = true;
            runner.TriggerNow();   // 一轮普通通道开始并卡住
            Assert.True(runner.TryVerifyContentNow(), "校验请求应被接受");
            runner.TriggerNow();   // 再排一个手动同步：与校验请求撞在同一拍
            gate.Set();            // 卡住的通道结束 → 派发时手动同步与校验请求同时在场

            Assert.True(WaitUntil(() => { lock (notes) return notes.Any(n => n is not null && n.Contains("全量内容校验")); }, 10000),
                $"混合触发后校验必须照常执行；各轮说明=[{string.Join(" | ", notes.Select(n => n ?? "(全量)"))}]");
        }
        finally
        {
            runner.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void runner_排队中的校验可以取消_不影响正在跑的普通通道()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-verify-cancel-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        using var gate = new ManualResetEventSlim(false);
        var blockNext = false;
        var notes = new List<string?>();
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("取消校验任务", SyncMode.Bidirectional, local, remote) { DebounceMs = 200, PollIntervalSec = 3600 },
            Path.Combine(root, "state.db"),
            passOverride: o =>
            {
                if (blockNext)
                {
                    blockNext = false;
                    gate.Wait(TimeSpan.FromSeconds(10));
                }
                return EmptyPass(o.VerifyAllContent ? "全量内容校验：0 个候选，修复 0 个" : null);
            });
        runner.PassCompleted += (_, e) => { lock (notes) notes.Add(e.Summary.ScanNote); };
        try
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.LastSummary is not null), "等待首轮");

            blockNext = true;
            runner.TriggerNow();
            Assert.True(runner.TryVerifyContentNow(), "校验请求应被接受");
            Assert.True(runner.IsVerifyPendingOrRunning);
            Assert.True(runner.TryCancelVerify(), "排队中的校验可以取消");
            Assert.False(runner.IsVerifyPendingOrRunning);
            gate.Set();   // 普通通道照常跑完
            Assert.True(WaitUntil(() => { lock (notes) return notes.Count >= 2 && runner.Status.State == SyncTaskState.Idle; }), "等待普通通道结束");

            Thread.Sleep(1200);   // 给「被错误保留的校验请求」留出执行时间
            string?[] snapshot;
            lock (notes) snapshot = [.. notes];
            Assert.DoesNotContain(snapshot, n => n is not null && n.Contains("全量内容校验"));
            Assert.Equal(SyncTaskState.Idle, runner.Status.State);
            Assert.False(runner.TryCancelVerify(), "没有排队/执行中的校验时取消返回 false");
        }
        finally
        {
            runner.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void runner_执行中的校验可以取消_任务回到空闲而不是错误()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-verify-cancel2-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var verifyCalls = 0;
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("取消校验任务2", SyncMode.Bidirectional, local, remote) { DebounceMs = 200, PollIntervalSec = 3600 },
            Path.Combine(root, "state.db"),
            passOverride: o =>
            {
                if (!o.VerifyAllContent) return EmptyPass();
                Interlocked.Increment(ref verifyCalls);
                // 模拟一次跑不完的校验：只有取消令牌能把它停下
                if (!o.Cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
                    return EmptyPass("全量内容校验：超时");
                o.Cancel.ThrowIfCancellationRequested();
                return EmptyPass("不该到这里");
            });
        try
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.LastSummary is not null), "等待首轮");

            Assert.True(runner.TryVerifyContentNow(), "校验请求应被接受");
            Assert.True(WaitUntil(() => Volatile.Read(ref verifyCalls) == 1), "校验通道开始执行");
            Assert.True(runner.IsVerifyPendingOrRunning);
            Assert.True(runner.TryCancelVerify(), "执行中的校验可以取消");
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle, 10000), $"取消后回到空闲，实际 {runner.Status.State}");
            Assert.False(runner.IsVerifyPendingOrRunning);
            Assert.Null(runner.Status.LastError);

            runner.TriggerNow();   // 任务还在：普通通道照常可跑
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "后续普通通道正常结束");
        }
        finally
        {
            runner.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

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
}
