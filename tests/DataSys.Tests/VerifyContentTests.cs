using DataSys.Core;
using DataSys.Core.Config;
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
