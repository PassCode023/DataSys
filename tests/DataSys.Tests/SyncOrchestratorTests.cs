using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>设置静态接缝 RunnerFactoryOverride（全局生效），必须与其他接缝使用者串行。</summary>
[Collection("ui-serial")]
public class SyncOrchestratorTests : IDisposable
{
    private readonly string _cfgPath = Path.Combine(Path.GetTempPath(), $"datasync-orch-{Guid.NewGuid():N}.json");
    private readonly string _stateDir = Path.Combine(Path.GetTempPath(), $"datasync-orch-{Guid.NewGuid():N}");
    private readonly string _la = MkDir(), _ra = MkDir(), _lb = MkDir(), _rb = MkDir();

    private static string MkDir()
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 15000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }

    [Fact]
    public void 启动全部已启用任务_禁用任务不启动_重载生效()
    {
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.Bidirectional, _la, _ra),
            new("B", SyncMode.ToRemote, _lb, _rb) { Enabled = false },
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);

        orch.StartAll();
        File.WriteAllText(Path.Combine(_la, "a.txt"), "A");
        File.WriteAllText(Path.Combine(_lb, "b.txt"), "B");

        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "a.txt"))), "启用任务应运行");
        Thread.Sleep(800);
        Assert.False(File.Exists(Path.Combine(_rb, "b.txt")), "禁用任务不应运行");

        // 重载：A 改为禁用，B 改为启用
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.Bidirectional, _la, _ra) { Enabled = false },
            new("B", SyncMode.ToRemote, _lb, _rb),
        ]);
        orch.Reload();

        File.WriteAllText(Path.Combine(_lb, "b2.txt"), "B2");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_rb, "b2.txt"))), "重载后新启用任务应运行");
        File.WriteAllText(Path.Combine(_la, "a2.txt"), "A2");
        Thread.Sleep(800);
        Assert.False(File.Exists(Path.Combine(_ra, "a2.txt")), "重载后禁用任务应停止");
    }

    /// <summary>v1.7.6（P2 整改）：Reload 要 Dispose 的 runner 通道卡住时（Stop 最长 Join 10 秒），
    /// 编排器的锁不得被 Dispose 占住——界面每秒的 Find/Tasks 轮询必须照常返回。
    /// 旧实现在锁内 Dispose：任务卡在通道里时整台界面跟着卡（Find 一等就是秒级）。</summary>
    [Fact]
    public void 重载销毁卡住的通道期间_编排器锁不被占用_Find立即返回()
    {
        TaskConfigStore.Save(_cfgPath, [new SyncTaskConfig("A", SyncMode.Bidirectional, _la, _ra)]);
        var slowPass = new ManualResetEventSlim(false);
        SyncOrchestrator.RunnerFactoryOverride = (config, db) => new SyncTaskRunner(config, db,
            retryDelays: [TimeSpan.FromHours(1)],
            passOverride: _ =>
            {
                slowPass.Wait(15_000);   // 故意不响应取消：制造「Dispose 很慢」的现场
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        try
        {
            using var orch = new SyncOrchestrator(_cfgPath, _stateDir);
            orch.StartAll();
            Assert.True(WaitUntil(() => orch.Find("A")!.Status.State == SyncTaskState.Syncing), "通道应进入进行中");

            var reloadTask = Task.Run(orch.Reload);
            Thread.Sleep(300);   // 让 Reload 走到 Dispose（旧实现在这里持有编排器锁）

            var sw = System.Diagnostics.Stopwatch.StartNew();
            _ = orch.Find("A");
            Assert.True(sw.ElapsedMilliseconds < 1000,
                $"Find 耗时 {sw.ElapsedMilliseconds} ms——Dispose 不得在编排器锁内执行");

            slowPass.Set();
            Assert.True(reloadTask.Wait(15_000), "Reload 应在通道放行后完成");
        }
        finally
        {
            SyncOrchestrator.RunnerFactoryOverride = null;
        }
    }

    /// <summary>v1.8.1：配置里出现重名任务时只启动第一个，其余忽略并写日志——
    /// 旧实现在字典键冲突处静默 continue（连日志都没有），用户看到「任务在列表里却永远不同步」。</summary>
    [Fact]
    public void 配置重名任务_只启动第一个_不崩溃不重复()
    {
        TaskConfigStore.Save(_cfgPath,
        [
            new("重复", SyncMode.ToRemote, _la, _ra),
            new("重复", SyncMode.ToRemote, _lb, _rb),   // 同名：第二个必须被忽略（否则字典键冲突被静默吞掉）
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);

        orch.StartAll();
        File.WriteAllText(Path.Combine(_la, "a.txt"), "A");

        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "a.txt"))), "第一个同名任务应正常运行");
        File.WriteAllText(Path.Combine(_lb, "b.txt"), "B");
        Thread.Sleep(800);
        Assert.False(File.Exists(Path.Combine(_rb, "b.txt")), "第二个同名任务不得启动");
        Assert.Single(orch.Tasks.Where(t => t.Name == "重复"));
    }

    /// <summary>v1.9：任务改名后状态库与历史目录迁移到新稳定名（基线续用，不重新全量重扫重哈希）——
    /// 旧实现改名=基线作废，大树首轮要几十分钟。目标库已存在时跳过迁移绝不覆盖。</summary>
    [Fact]
    public void 任务改名_状态库与历史目录迁移_续传照常()
    {
        TaskConfigStore.Save(_cfgPath, [new("旧名", SyncMode.ToRemote, _la, _ra)]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);
        orch.StartAll();
        File.WriteAllText(Path.Combine(_la, "a.txt"), "A");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "a.txt"))), "改名前应先同步建立基线");
        File.WriteAllText(Path.Combine(_la, "a.txt"), "A2");   // 覆盖一轮：旧版进历史库
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "a.txt")) && File.ReadAllText(Path.Combine(_ra, "a.txt")) == "A2"));

        TaskConfigStore.Save(_cfgPath, [new("新名", SyncMode.ToRemote, _la, _ra)]);
        orch.RenameTaskState("旧名", "新名");
        orch.Reload();

        var newDb = Path.Combine(_stateDir, $"{SyncOrchestrator.SafeName("新名")}-{SyncOrchestrator.StableDbStamp("新名")}.db");
        var oldDb = Path.Combine(_stateDir, $"{SyncOrchestrator.SafeName("旧名")}-{SyncOrchestrator.StableDbStamp("旧名")}.db");
        Assert.True(File.Exists(newDb), "状态库应迁移到新稳定名");
        Assert.False(File.Exists(oldDb), "旧稳定库不应残留");
        var newHist = Path.Combine(_stateDir, "history", DataSys.Core.History.HistoryStore.HistoryDirName("新名"));
        Assert.True(Directory.Exists(newHist) && Directory.GetFiles(newHist, "*", SearchOption.AllDirectories).Length >= 1,
            "历史目录应随改名迁移且内容完整");
        Assert.False(Directory.Exists(Path.Combine(_stateDir, "history", DataSys.Core.History.HistoryStore.HistoryDirName("旧名"))));
        Assert.NotNull(orch.Find("新名"));
        Assert.Null(orch.Find("旧名"));

        File.WriteAllText(Path.Combine(_la, "b.txt"), "B");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "b.txt"))), "改名重载后应照常同步");
    }

    /// <summary>v1.9：目标状态库已存在（曾建过同名任务又删除）时跳过迁移，绝不覆盖既有库。</summary>
    [Fact]
    public void 任务改名_目标库已存在_跳过迁移不覆盖()
    {
        var staleDb = Path.Combine(_stateDir, $"{SyncOrchestrator.SafeName("新名")}-{SyncOrchestrator.StableDbStamp("新名")}.db");
        Directory.CreateDirectory(_stateDir);
        File.WriteAllText(staleDb, "stale-but-must-not-be-overwritten");

        TaskConfigStore.Save(_cfgPath, [new("旧名", SyncMode.ToRemote, _la, _ra)]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);
        orch.StartAll();
        File.WriteAllText(Path.Combine(_la, "a.txt"), "x");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "a.txt"))), "先同步一轮建立旧名基线");

        var oldDb = Path.Combine(_stateDir, $"{SyncOrchestrator.SafeName("旧名")}-{SyncOrchestrator.StableDbStamp("旧名")}.db");
        Assert.True(File.Exists(oldDb));
        orch.RenameTaskState("旧名", "新名");

        Assert.True(File.Exists(oldDb), "旧库保留（迁移被跳过）");
        Assert.True(File.ReadAllText(staleDb) == "stale-but-must-not-be-overwritten", "目标库绝不被覆盖");
    }

    // ---------- v2.0.2：配置校验与重载语义 ----------

    private sealed class CapturingLogger : DataSys.Core.Logging.ISyncLogger
    {
        public List<string> Lines { get; } = [];
        public void Info(string message) { lock (Lines) Lines.Add("INFO " + message); }
        public void Warn(string message) { lock (Lines) Lines.Add("WARN " + message); }
        public void Error(string message) { lock (Lines) Lines.Add("ERROR " + message); }
    }

    [Fact]
    public void 配置内容未变的任务_重载后不重建Runner_仅修改的任务重建()
    {
        // 旧实现用 record 默认相等比较 string[] ExcludePatterns（引用比较）：JSON 每次重载都是新数组，
        // 于是所有任务都被判「配置变了」→ 全部重建、进行中的同步被打断、首轮又全量扫描
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.ToRemote, _la, _ra),
            new("B", SyncMode.ToRemote, _lb, _rb),
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);
        orch.StartAll();
        Assert.True(WaitUntil(() => orch.Find("A")!.Status.LastSummary is not null && orch.Find("B")!.Status.LastSummary is not null),
            "等待两个任务首轮完成");
        var a = orch.Find("A");
        var b = orch.Find("B");
        Assert.NotNull(a);
        Assert.NotNull(b);

        // 只改 B
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.ToRemote, _la, _ra),
            new("B", SyncMode.ToRemote, _lb, _rb) { DebounceMs = 1500 },
        ]);
        orch.Reload();
        Assert.Same(a, orch.Find("A"));
        Assert.NotSame(b, orch.Find("B"));

        // 原样保存（数组引用必然不同、内容一致）：也不得重建
        var a2 = orch.Find("A");
        var b2 = orch.Find("B");
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.ToRemote, _la, _ra),
            new("B", SyncMode.ToRemote, _lb, _rb) { DebounceMs = 1500 },
        ]);
        orch.Reload();
        Assert.Same(a2, orch.Find("A"));
        Assert.Same(b2, orch.Find("B"));
    }

    [Fact]
    public void 非法配置任务_跳过并记日志_其余任务照常启动()
    {
        var logger = new CapturingLogger();
        TaskConfigStore.Save(_cfgPath,
        [
            new("坏任务", SyncMode.ToRemote, "bad\0path", _ra),
            new("好任务", SyncMode.ToRemote, _lb, _rb),
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir, logger);
        orch.StartAll();   // 不得因坏配置抛异常中断其余任务

        Assert.Null(orch.Find("坏任务"));
        Assert.NotNull(orch.Find("好任务"));
        File.WriteAllText(Path.Combine(_lb, "ok.txt"), "ok");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_rb, "ok.txt"))), "合法任务应照常同步");
        Assert.True(logger.Lines.Any(l => l.Contains("坏任务") && l.Contains("跳过")), "跳过必须写日志、让用户可见");
        Assert.Contains("配置无效", orch.GetTaskError("坏任务"));   // v2.0.3：原因供界面展示
        Assert.Null(orch.GetTaskError("好任务"));
    }

    [Fact]
    public void 任务名只差大小写_按重名只启动第一个()
    {
        TaskConfigStore.Save(_cfgPath,
        [
            new("Work", SyncMode.ToRemote, _la, _ra),
            new("work", SyncMode.ToRemote, _lb, _rb),
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);
        orch.StartAll();

        Assert.Single(orch.Tasks);
        Assert.NotNull(orch.Find("Work"));
        Assert.Null(orch.Find("work"));
    }

    [Fact]
    public void 越界数值任务_启动时归一化_负保留天数夹到1()
    {
        TaskConfigStore.Save(_cfgPath,
        [
            new("边界值", SyncMode.ToRemote, _la, _ra)
            {
                DebounceMs = 0,
                PollIntervalSec = -1,
                HistoryRetentionDays = -7,
                HistoryMaxVersions = 0,
                HistoryMaxMB = -5,
            },
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);
        orch.StartAll();

        var runner = orch.Find("边界值");
        Assert.NotNull(runner);
        Assert.Equal(100, runner.Config.DebounceMs);
        Assert.Equal(1, runner.Config.PollIntervalSec);
        Assert.Equal(1, runner.Config.HistoryRetentionDays);
        Assert.Equal(1, runner.Config.HistoryMaxVersions);
        Assert.Equal(0, runner.Config.HistoryMaxMB);
    }

    public void Dispose()
    {
        foreach (var d in new[] { _la, _ra, _lb, _rb })
            try { Directory.Delete(d, true); } catch { }
        try { File.Delete(_cfgPath); } catch { }
        try { Directory.Delete(_stateDir, true); } catch { }
    }
}
