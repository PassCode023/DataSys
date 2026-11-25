using DataSys.App;
using DataSys.App.UI;
using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;
using Exec = DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>同步进度事件流：执行器/通道逐动作上报，任务运行时聚合为可查询的实时快照。</summary>
[Collection("ui-serial")]
public class SyncProgressTests : IDisposable
{
    private readonly string _l = Mk("l");
    private readonly string _r = Mk("r");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-prog-{Guid.NewGuid():N}.db");

    private static string Mk(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-prog-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    private string L(string rel) => Path.Combine(_l, rel.Replace('/', '\\'));
    private string R(string rel) => Path.Combine(_r, rel.Replace('/', '\\'));

    public void Dispose()
    {
        try { Directory.Delete(_l, true); } catch { }
        try { Directory.Delete(_r, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    [Fact]
    public void 空轮_不得冲掉最近一次有动作的轮次展示()
    {
        // v1.7.0 P1：30 秒例行对账/回声空轮（无任何动作）不得把详情面板的
        // 「上轮同步」摘要、动作清单、字节速率、时间戳冲成 0（v1.4.1 只保住了累计计数，
        // 面板快照仍被空轮覆盖——实测同步 20 个文件 3 秒后面板变「复制 0」）。
        var first = new SyncPassResult(2, 0, 0, 0, [],
            ["复制 本地→远程 a.txt", "复制 本地→远程 b.txt"])
        {
            ConflictDetails = [],
            Actions =
            [
                new SyncActionRecord(DateTime.UtcNow, "复制", "本地→远程", "a.txt", 1, true, null, "复制到远程"),
                new SyncActionRecord(DateTime.UtcNow, "复制", "本地→远程", "b.txt", 1, true, null, "复制到远程"),
            ],
            UpBytes = 100,
        };
        var empty = new SyncPassResult(0, 0, 0, 0, [], []) { ConflictDetails = [], Actions = [] };
        var seq = new Queue<SyncPassResult>([first, empty]);
        var firstAt = DateTime.UtcNow;
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 100, PollIntervalSec = 3600 },
            _db, null, null, _ => seq.Dequeue());
        var passes = 0;
        var bothDone = new ManualResetEventSlim();
        runner.PassCompleted += (_, e) =>
        {
            var n = Interlocked.Increment(ref passes);
            if (n == 1)
            {
                firstAt = e.Summary.CompletedAtUtc;
                runner.TriggerNow();   // 测试环境下无文件变化事件，显式触发空轮
            }
            else bothDone.Set();
        };

        runner.Start();
        Assert.True(bothDone.Wait(TimeSpan.FromSeconds(10)), "两轮通道未完成");
        Thread.Sleep(100);   // 等收尾事件稳定

        var status = runner.Status;
        Assert.NotNull(status.LastSummary);
        Assert.Equal(2, status.LastSummary!.Copied);          // 旧行为 = 0：空轮覆盖摘要
        Assert.Equal(100, status.Live!.BytesUp);              // 旧行为 = 0（passOverride 不经进度上报器，Total 不在断言范围）
        Assert.NotEmpty(status.Live!.LastLog);                // 旧行为 = 空：动作清单被清
        Assert.NotEmpty(status.Live!.LastActions!);
        Assert.Equal(firstAt, status.LastPassAtUtc);          // 空轮不算「同步过」，时间戳保留
    }

    [Fact]
    public void 有动作的轮次_照常覆盖展示()
    {
        // 守卫：保留语义不得挡住真实的下一轮结果
        var first = new SyncPassResult(2, 0, 0, 0, [], ["复制 本地→远程 a.txt", "复制 本地→远程 b.txt"])
        {
            ConflictDetails = [],
            Actions = [new SyncActionRecord(DateTime.UtcNow, "复制", "本地→远程", "a.txt", 1, true, null, "复制到远程")],
        };
        var second = new SyncPassResult(5, 1, 0, 0, [], ["删除 远程→本地 old.txt", "复制 本地→远程 new.txt"])
        {
            ConflictDetails = [],
            Actions = [new SyncActionRecord(DateTime.UtcNow, "删除", "远程→本地", "old.txt", 0, true, null, "删除了远程的文件")],
        };
        var seq = new Queue<SyncPassResult>([first, second]);
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 100, PollIntervalSec = 3600 },
            _db, null, null, _ => seq.Dequeue());
        var passes = 0;
        var bothDone = new ManualResetEventSlim();
        runner.PassCompleted += (_, _) =>
        {
            if (Interlocked.Increment(ref passes) == 1) runner.TriggerNow();
            else if (passes >= 2) bothDone.Set();
        };

        runner.Start();
        Assert.True(bothDone.Wait(TimeSpan.FromSeconds(10)), "两轮通道未完成");

        Assert.Equal(5, runner.Status.LastSummary!.Copied);
        Assert.Equal(1, runner.Status.LastSummary!.Deleted);
    }

    [Fact]
    public void 执行器_逐动作上报总数完成数与当前项()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("a.txt"), "a");
        File.WriteAllText(L("b.txt"), "b");
        var mtime = DateTime.UtcNow;
        var events = new List<SyncPassProgress>();

        SyncExecutor.Execute(
        [
            new ActionItem(ActionKind.CopyToRemote, "a.txt", new FileEntry("a.txt", 1, mtime, false)),
            new ActionItem(ActionKind.CopyToRemote, "b.txt", new FileEntry("b.txt", 1, mtime, false)),
        ], _l, _r, store, new SyncPassOptions { Progress = new Collector(events) });

        Assert.Contains(events, e => e.Phase == SyncProgressPhase.Execute && e.Total == 2 && e.Done == 0 && e.Current != null);
        // 小文件是并行复制的：两个动作各自「完成数加一、再上报日志行」，另一个线程可能插在中间，
        // 所以不能断言「恰好存在完成数=1 的日志事件」（实测约每 600 轮出现一次，负载高时更易撞上）。
        // 只断言与线程交织无关的性质：每个动作完成后各上报一行日志，且带着增长后的完成数
        Assert.Equal(2, events.Count(e => e.Phase == SyncProgressPhase.Execute && e.LogLine != null && e.Done > 0));
        var last = events[^1];
        Assert.Equal(2, last.Done);
        Assert.Equal(2, last.Total);
    }

    [Fact]
    public void 执行器_失败动作携带失败事件与原因()
    {
        using var store = new SqliteStateStore(_db);
        var src = L("locked.txt");
        File.WriteAllText(src, "x");
        using var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);
        var events = new List<SyncPassProgress>();

        SyncExecutor.Execute(
        [
            new ActionItem(ActionKind.CopyToRemote, "locked.txt", new FileEntry("locked.txt", 1, DateTime.UtcNow, false)),
        ], _l, _r, store, new SyncPassOptions { Progress = new Collector(events) });

        var failure = events.FirstOrDefault(e => e.Failure != null);
        Assert.NotNull(failure);
        Assert.Equal("locked.txt", failure!.Failure!.Action.RelPath);
        Assert.False(string.IsNullOrWhiteSpace(failure.Failure.Reason));
    }

    [Fact]
    public void 通道_按扫描比对执行三阶段上报()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("a.txt"), "a");
        var events = new List<SyncPassProgress>();

        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None,
            new SyncPassOptions { Progress = new Collector(events) });

        var phases = events.Select(e => e.Phase).Distinct().ToList();
        Assert.Contains(SyncProgressPhase.Scan, phases);
        Assert.Contains(SyncProgressPhase.Diff, phases);
        Assert.Contains(SyncProgressPhase.Execute, phases);
    }

    [Fact]
    public void 运行时_占用文件进失败清单_解锁后重试清零()
    {
        var src = L("locked.txt");
        File.WriteAllText(src, "data");

        // 先独占占用，再启动 runner——保证首轮必然撞上占用（顺序不可颠倒）
        FileStream? lockStream = null;
        for (var attempt = 0; lockStream is null; attempt++)
        {
            try
            {
                lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(200);
            }
        }

        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 100, PollIntervalSec = 3600 },
            _db, retryDelays: [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(300)]);
        runner.Start();

        using (lockStream)
        {
            Assert.True(WaitUntil(() => runner.Status.Live!.Failures.Any(f => f.Action.RelPath == "locked.txt")),
                "失败清单应包含被占用文件");
            Assert.True(WaitUntil(() => runner.Status.Live!.NextRetryHint.Contains("重试")), "应出现重试提示");
        }   // 解锁

        // 重试自动补拷成功 → 失败清单清零
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_r, "locked.txt"))), "解锁后重试应补拷");
        Assert.True(WaitUntil(() => runner.Status.Live!.Failures.Count == 0), "成功后失败清单应清零");
        Assert.True(WaitUntil(() => runner.Status.Live!.NextRetryHint == ""), "成功后重试提示应清除");
    }

    [Fact]
    public void 应用版本号_主次构建格式可读()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+", AppInfo.DisplayVersion);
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

    /// <summary>同步收集器。小文件并行复制时执行器会从多个线程同时回调，所以加锁。</summary>
    private sealed class Collector(List<SyncPassProgress> sink) : IProgress<SyncPassProgress>
    {
        public void Report(SyncPassProgress value)
        {
            lock (sink) sink.Add(value);
        }
    }

    // ---------- 状态×阶段快照一致性 + 扫描进度可见性（用户实测：状态空闲但阶段显示扫描中，自相矛盾） ----------

    [Fact]
    public void 运行时_非同步状态时阶段必为空闲_扫描比对阶段必处于同步中()
    {
        File.WriteAllText(L("a.txt"), "a");
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("snap", SyncMode.Bidirectional, _l, _r) { PollIntervalSec = 1, DebounceMs = 200 },
            _db);
        var firstPass = new ManualResetEventSlim();
        runner.PassCompleted += (_, _) =>
        {
            firstPass.Set();
            Thread.Sleep(400);   // 故意拖慢完成回调，放大历史「状态已空闲、阶段还是扫描/执行」的竞态窗口
        };

        runner.Start();
        Assert.True(firstPass.Wait(TimeSpan.FromSeconds(10)), "首轮未完成");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long reads = 0, idleWithPhase = 0, scanWithoutSyncing = 0;
        while (sw.Elapsed < TimeSpan.FromSeconds(4))
        {
            var s = runner.Status;
            var phase = s.Live?.Phase ?? Exec.SyncProgressPhase.Idle;
            reads++;
            if (s.State == SyncTaskState.Idle && phase != Exec.SyncProgressPhase.Idle) idleWithPhase++;
            if (phase is Exec.SyncProgressPhase.Scan or Exec.SyncProgressPhase.Diff
                && s.State != SyncTaskState.Syncing) scanWithoutSyncing++;
        }

        Assert.True(reads > 500, $"快照读取过少：{reads}");
        Assert.Equal(0, idleWithPhase);
        Assert.Equal(0, scanWithoutSyncing);
    }

    [Fact]
    public void 运行时_扫描阶段上报已扫描条目数_完成后保留上轮扫描总数()
    {
        File.WriteAllText(L("a.txt"), "a");
        File.WriteAllText(L("b.txt"), "b");
        Directory.CreateDirectory(L("sub"));
        File.WriteAllText(L("sub/c.txt"), "c");

        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("scan", SyncMode.Bidirectional, _l, _r) { PollIntervalSec = 3600 },
            _db);
        LiveProgress seen = null;
        var done = new ManualResetEventSlim();
        runner.PassCompleted += (_, e) =>
        {
            seen = runner.Status.Live;
            done.Set();
        };

        runner.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "首轮未完成");

        // 通道进行中扫描计数无法事后回放；这里验证两个可观测结果：
        // 1) 完成后的快照保留「上轮扫描总数」；高负载下回声触发的第二轮会把远端条目也计入（4~8 均合法）
        Assert.NotNull(seen);
        Assert.True(seen.LastScanItems >= 4, $"上轮扫描总数应 ≥4，实际 {seen.LastScanItems}");
    }

    [Fact]
    public void 执行阶段头部含预计剩余时间_由速度与剩余量推得()
    {
        // UI 文案层：EtaSecondsToText 的语义锁定（速度未知时不出预计时间）
        Assert.Equal("不到 1 秒", MainForm.EtaSecondsToText(0.2));
        Assert.Equal("约 5 秒", MainForm.EtaSecondsToText(5));
        Assert.Equal("约 3 分钟", MainForm.EtaSecondsToText(185));
    }

    [Fact]
    public void 运行时_冲突后的空轮不得清空冲突表()
    {
        // 回归：冲突发生后的例行空轮（无任何动作）曾把冲突表清空（用户实测：执行完就消失）
        File.WriteAllText(L("c.txt"), "local-version");
        File.WriteAllText(R("c.txt"), "remote-version");
        File.SetLastWriteTimeUtc(L("c.txt"), DateTime.UtcNow);            // 本地更新 → 本地胜出
        File.SetLastWriteTimeUtc(R("c.txt"), DateTime.UtcNow.AddHours(-2));
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.Bidirectional, _l, _r) { DebounceMs = 150, PollIntervalSec = 3600 },
            _db);
        runner.Start();

        // 首轮：冲突发生（两端各自新建同名不同内容）
        Assert.True(WaitUntil(() => runner.Status.Live?.LastConflicts?.Count >= 1), "首轮应记录冲突");
        var first = runner.Status.Live!.LastConflicts![0];
        Assert.Equal("c.txt", first.RelPath);
        Assert.Equal("本地", first.WinnerSide);

        // 随后的空轮（无任何变化）不得清空冲突表
        Thread.Sleep(1500);   // 覆盖 debounce + 回声触发至少一轮
        var live = runner.Status.Live!;
        Assert.True(live.LastConflicts is { Count: >= 1 }, "空轮不得清空冲突表");
        Assert.Equal("c.txt", live.LastConflicts![0].RelPath);
        Assert.Equal("本地", live.LastConflicts![0].WinnerSide);
    }

    [Fact]
    public void 底部状态栏_空闲不得说成运行中_各状态分段计数()
    {
        // 全部空闲：措辞与状态列完全一致（等待文件变化），绝不出现"运行中"
        Assert.Equal("1 个等待文件变化　已启用 1/1", MainForm.BuildStatusText(total: 1, enabled: 1, syncing: 0, paused: 0, errors: 0));
        // 有任务正在同步：其余任务的状态也分段呈现
        Assert.Equal("1 个同步中　1 个等待文件变化　已启用 2/2", MainForm.BuildStatusText(2, 2, syncing: 1, paused: 0, errors: 0));
        // 暂停/异常各自分段
        Assert.Contains("1 个已暂停", MainForm.BuildStatusText(3, 3, syncing: 0, paused: 1, errors: 0));
        Assert.Contains("1 个异常重试中", MainForm.BuildStatusText(3, 3, syncing: 0, paused: 0, errors: 1));
        // 混合状态
        Assert.Contains("2 个同步中", MainForm.BuildStatusText(5, 4, syncing: 2, paused: 1, errors: 1));
        // 空列表
        Assert.Equal("尚无启用中的任务　已启用 0/0", MainForm.BuildStatusText(0, 0, 0, 0, 0));
        // 已禁用多于启用
        Assert.Contains("已启用 1/3", MainForm.BuildStatusText(3, 1, syncing: 0, paused: 0, errors: 0));
    }

    [Fact]
    public void 运行时_累计统计与文件动作历史跨轮累积_不被空轮清零()
    {
        // 回归：明细/计数原为「最近一轮」快照，30 秒空轮询一过就把上一轮结果抹成 0（用户实测：文件同步成功但明细全空）
        File.WriteAllText(L("a.txt"), "a");
        File.WriteAllText(L("b.txt"), "b");
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 150, PollIntervalSec = 3600 },
            _db);
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.Live?.Totals?.Copied >= 2), "首轮应累计复制 2");

        // 第二轮：修改 a.txt（watcher 触发增量轮）
        File.WriteAllText(L("a.txt"), "a2");
        Assert.True(WaitUntil(() => runner.Status.Live?.Totals?.Copied >= 3), "增量轮应累计复制 3");

        var live = runner.Status.Live!;
        Assert.Equal(3, live.Totals!.Copied);
        Assert.True(live.LastActions!.Count >= 3, "文件动作历史应跨轮累积");
        Assert.Equal("a.txt", live.LastActions[0].RelPath);   // 最新在前
    }

    [Fact]
    public void 暂停状态立即同步提示_措辞锁定()
    {
        Assert.Equal("任务「SmokeTest」已暂停，请先点「恢复」后再立即同步。", MainForm.PausedSyncHint("SmokeTest"));
    }
}
