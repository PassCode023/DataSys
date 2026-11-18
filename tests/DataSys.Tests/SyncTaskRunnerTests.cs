using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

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
}
