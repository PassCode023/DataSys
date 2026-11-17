using DataSys.App;
using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>同步进度事件流：执行器/通道逐动作上报，任务运行时聚合为可查询的实时快照。</summary>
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
        Assert.Contains(events, e => e.Phase == SyncProgressPhase.Execute && e.Done == 1 && e.LogLine != null);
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
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 100, PollIntervalSec = 3600 },
            _db, retryDelays: [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(300)]);
        runner.Start();

        // 独占占用源文件 → 首轮复制失败进实时失败清单
        using (var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(WaitUntil(() => runner.Status.Live!.Failures.Any(f => f.Action.RelPath == "locked.txt")),
                "失败清单应包含被占用文件");
            Assert.Contains("重试", runner.Status.Live!.NextRetryHint);
        }   // 解锁

        // 重试自动补拷成功 → 失败清单清零
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_r, "locked.txt"))), "解锁后重试应补拷");
        Assert.True(WaitUntil(() => runner.Status.Live!.Failures.Count == 0), "成功后失败清单应清零");
        Assert.Equal("", runner.Status.Live!.NextRetryHint);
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

    /// <summary>同步收集器（执行器在线程内直接回调，测试无需跨线程）。</summary>
    private sealed class Collector(List<SyncPassProgress> sink) : IProgress<SyncPassProgress>
    {
        public void Report(SyncPassProgress value) => sink.Add(value);
    }
}
