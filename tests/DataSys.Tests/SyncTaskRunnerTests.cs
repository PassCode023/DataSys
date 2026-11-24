using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>任务运行时集成：真实 FileSystemWatcher + 防抖 + 轮询 + 重试队列。使用临时目录与小时间参数。</summary>
[Collection("ui-serial")]
public class SyncTaskRunnerTests : IDisposable
{
    private readonly string _local = MkDir("l");
    private readonly string _remote = MkDir("r");

    private static string MkDir(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-rt-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    private static string DbPath() => Path.Combine(Path.GetTempPath(), $"datasync-rt-{Guid.NewGuid():N}.db");

    private string L(string name) => Path.Combine(_local, name);
    private string R(string name) => Path.Combine(_remote, name);

    /// <summary>轮询等待条件成立，超时返回 false（避免测试卡死）。</summary>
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

    private static SyncTaskConfig Config(SyncMode mode, string local, string remote,
        int debounceMs = 200, int pollIntervalSec = 3600) =>
        new("t", mode, local, remote)
        {
            DebounceMs = debounceMs,
            PollIntervalSec = pollIntervalSec,
        };

    public void Dispose()
    {
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
    }

    [Fact]
    public void 通道进行中点立即同步_收尾后立即补跑_不丢失()
    {
        // v1.7.0：用户显式「立即同步」走独立 _manualSync 旗标，通道收尾后立即执行；
        // 旧实现与回声共用 _passRequested，会被 FinishLive 静默丢弃（点一次白点一次）
        var started = 0;
        var firstDone = new ManualResetEventSlim();
        var secondStarted = new ManualResetEventSlim();
        using var runner = new SyncTaskRunner(
            Config(SyncMode.Bidirectional, _local, _remote, pollIntervalSec: 3600), DbPath(),
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref started);
                if (n == 1)
                {
                    firstDone.Set();
                    Thread.Sleep(150);   // 首轮拖长，制造「通道进行中」窗口
                }
                else
                {
                    secondStarted.Set();
                }
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();
        Assert.True(firstDone.Wait(10_000), "首轮未开始");

        runner.TriggerNow();   // 通道进行中的用户点击
        Assert.True(secondStarted.Wait(10_000), "进行中的立即同步应在收尾后立即执行");
    }

    [Fact]
    public void 通道进行中的真实改动_收尾后照常防抖触发()
    {
        // v1.7.0 回声空轮修复的边界：进行中的事件无法当场判回声（受影响清单收尾才发布），
        // 收尾解除防抖时必须对登记的路径逐个裁决——真实改动不得被误杀（否则只能等轮询兜底）。
        // 仅首轮注入（拖出「进行中」窗口），后续轮走真实引擎完成复制。
        var db = DbPath();
        var started = 0;
        var firstStarted = new ManualResetEventSlim();
        using var runner = new SyncTaskRunner(
            Config(SyncMode.Bidirectional, _local, _remote, debounceMs: 200, pollIntervalSec: 3600), db,
            passOverride: options =>
            {
                if (Interlocked.Increment(ref started) == 1)
                {
                    firstStarted.Set();       // 首轮已进入「进行中」窗口
                    Thread.Sleep(300);        // 首轮拖长，覆盖用户写入的时点
                    return new SyncPassResult(0, 0, 0, 0, [], []);
                }
                var store = new SqliteStateStore(db);
                try
                {
                    return SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None, options);
                }
                finally { store.Dispose(); }
            });
        runner.Start();
        Assert.True(firstStarted.Wait(10_000), "首轮开始");
        File.WriteAllText(L("mid-pass.txt"), "written during pass 1");   // 通道进行中的真实改动

        Assert.True(WaitUntil(() => File.Exists(R("mid-pass.txt")), timeoutMs: 5000),
            "进行中的真实改动应在收尾+防抖后照常同步");
    }

    [Fact]
    public void 启动即跑首轮_存量文件落位()
    {
        File.WriteAllText(L("a.txt"), "A");
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());

        runner.Start();

        Assert.True(WaitUntil(() => File.Exists(R("a.txt"))), "启动首轮应把本地存量文件同步到远程");
        Assert.Equal("A", File.ReadAllText(R("a.txt")));
    }

    [Fact]
    public void 双向_本地新建_防抖后实时同步远程()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "等待首轮完成");

        File.WriteAllText(L("new-local.txt"), "hello");

        Assert.True(WaitUntil(() => File.Exists(R("new-local.txt"))), "本地新建应在防抖后同步到远程");
    }

    [Fact]
    public void 双向_远程新建_实时同步本地()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(R("new-remote.txt"), "world");

        Assert.True(WaitUntil(() => File.Exists(L("new-remote.txt"))), "远程新建应同步到本地");
    }

    [Fact]
    public void 轮询兜底_无变更通知也能发现远程新文件()
    {
        // pollIntervalSec 最小为 1s：watcher 事件不可靠（如网盘映射盘符）时由轮询保证最终同步
        using var runner = new SyncTaskRunner(Config(SyncMode.ToLocal, _local, _remote, pollIntervalSec: 1), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(R("poll-pickup.txt"), "polled");

        Assert.True(WaitUntil(() => File.Exists(L("poll-pickup.txt")), timeoutMs: 15000), "轮询应发现远程新文件并同步到本地");
    }

    [Fact]
    public void 暂停时变动不触发同步_恢复后TriggerNow补上()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        runner.Pause();
        File.WriteAllText(L("while-paused.txt"), "x");
        Thread.Sleep(1000);
        Assert.False(File.Exists(R("while-paused.txt")));

        runner.Resume();
        runner.TriggerNow();

        Assert.True(WaitUntil(() => File.Exists(R("while-paused.txt"))), "恢复并手动触发后应补同步");
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "补同步完成后应回到空闲");
    }

    [Fact]
    public void 被占用文件进重试队列_解锁后自动补拷()
    {
        var src = L("locked.txt");
        File.WriteAllText(src, "data");
        // 自定义快速重试节奏，测试不用等默认的 5s
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote),
            DbPath(), retryDelays: [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(300)]);
        using (var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "首轮应完成（失败动作不阻塞通道）");
            Assert.False(File.Exists(R("locked.txt")), "被占用文件不应被同步");
        }   // 解锁

        Assert.True(WaitUntil(() => File.Exists(R("locked.txt")), timeoutMs: 15000), "解锁后重试队列应补拷成功");
    }

    [Fact]
    public void 冲突副本产生时_通道完成后状态可查询()
    {
        var t = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("c.txt"), "local");
        File.SetLastWriteTimeUtc(L("c.txt"), t);
        File.WriteAllText(R("c.txt"), "remote");
        File.SetLastWriteTimeUtc(R("c.txt"), t.AddHours(-1));

        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        int maxConflicts = 0;
        runner.PassCompleted += (_, e) => maxConflicts = Math.Max(maxConflicts, e.Summary.Conflicts);
        runner.Start();

        Assert.True(WaitUntil(() => Directory.GetFiles(_remote, "c.conflict-*.txt").Length == 1),
            "远程应产生冲突副本");
        Assert.True(WaitUntil(() => maxConflicts >= 1), "通道摘要应反映冲突");
    }

    [Fact]
    public void 停止后不再响应文件变动()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        runner.Stop();
        File.WriteAllText(L("after-stop.txt"), "x");
        Thread.Sleep(1000);

        Assert.False(File.Exists(R("after-stop.txt")));
    }

    // ---------- v1.5.0 P0-1：停止取消进行中的通道 ----------

    [Fact]
    public void 停止时进行中的通道被取消_Stop快速返回_不置错误()
    {
        // passOverride 模拟一条长通道（120 万级首轮）：阻塞在取消令牌上，直到 Stop 触发取消才返回。
        // 未取消时该通道会阻塞 30s —— Stop 的 Join(10s) 必然超时，本测试以耗时区分新旧行为。
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath(),
            passOverride: options =>
            {
                options.Cancel.WaitHandle.WaitOne(30_000);
                throw new OperationCanceledException(options.Cancel);
            });
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Syncing), "通道应已开始");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        runner.Stop();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8),
            $"Stop 应取消进行中的通道快速返回，实际耗时 {sw.Elapsed.TotalSeconds:F1}s");
        Assert.Equal(SyncTaskState.Idle, runner.Status.State);
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));
    }

    [Fact]
    public void 停止后通道循环线程退出_不再空转()
    {
        // PassLoop 原先在 _running=false 后会无限空转（每秒重入锁直到进程退出），每个停止过的任务烧一个核
        System.Threading.Thread? loopThread = null;
        var seen = new ManualResetEventSlim(false);
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath(),
            passOverride: _ =>
            {
                loopThread = Thread.CurrentThread;
                seen.Set();
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();
        Assert.True(seen.Wait(10_000), "通道应已开始");

        runner.Stop();

        Assert.True(WaitUntil(() => loopThread is not null && !loopThread.IsAlive, timeoutMs: 5000),
            "停止后通道循环线程应退出，而非空转直到进程退出");
    }

    // ---------- v1.5.0 P0-3：轮询相位重置 ----------

    [Fact]
    public void 长通道结束后_下一轮轮询至少空出一个完整间隔()
    {
        // 占空比缺陷：轮询计时器周期性置位 _pollDue，通道耗时超过轮询间隔时旗标在通道结束时恒为真
        // → 下一轮紧贴着开跑 → 120 万级任务 100% 时间在扫描，网络盘持续高负载（v1.5.0 评估 P0-3）
        var passStarts = new List<DateTime>();
        var passEnds = new List<DateTime>();
        var gate = new object();
        var firstPassDone = new ManualResetEventSlim(false);
        using var runner = new SyncTaskRunner(
            Config(SyncMode.Bidirectional, _local, _remote, pollIntervalSec: 1), DbPath(),
            passOverride: _ =>
            {
                lock (gate) passStarts.Add(DateTime.UtcNow);
                if (passStarts.Count == 1)
                {
                    Thread.Sleep(2500);   // 模拟长通道：首轮耗时超过 1s 轮询间隔
                    lock (gate) passEnds.Add(DateTime.UtcNow);
                    firstPassDone.Set();
                }
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();
        Assert.True(firstPassDone.Wait(20_000), "首轮长通道应完成");

        Assert.True(WaitUntil(() => { lock (gate) return passStarts.Count >= 2; }, timeoutMs: 10_000),
            "轮询最终应触发第二轮");

        DateTime gapStart, nextStart;
        lock (gate)
        {
            gapStart = passEnds[0];
            nextStart = passStarts[1];
        }
        Assert.True(nextStart - gapStart >= TimeSpan.FromMilliseconds(800),
            $"长通道结束后应至少空出一个轮询间隔（≥0.8s），实际间隔 {(nextStart - gapStart).TotalMilliseconds:F0}ms");
    }
}
