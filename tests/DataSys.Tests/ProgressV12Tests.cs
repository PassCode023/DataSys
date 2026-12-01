using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>v1.2 进度增强：字节量上报、完成后保留上轮进度、自身写入回声抑制。</summary>
public class ProgressV12Tests : IDisposable
{
    private readonly string _l = Mk("l");
    private readonly string _r = Mk("r");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-v12-{Guid.NewGuid():N}.db");

    private static string Mk(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-v12-{tag}-{Guid.NewGuid():N}");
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
    public void 执行器_复制完成事件携带累计字节量()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("big.txt"), new string('x', 4096));
        var events = new List<SyncPassProgress>();

        SyncExecutor.Execute(
        [
            new ActionItem(ActionKind.CopyToRemote, "big.txt",
                new FileEntry("big.txt", 4096, File.GetLastWriteTimeUtc(L("big.txt")), false)),
        ], _l, _r, store, new SyncPassOptions { Progress = new Collector(events) });

        var last = events[^1];
        Assert.Equal(4096, last.BytesDone);   // 完成时累计 4096 字节
    }

    [Fact]
    public void 通道完成后_快照保留上轮总数完成数与起止时间()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("a.txt"), "aaa");
        var events = new List<SyncPassProgress>();

        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None,
            new SyncPassOptions { Progress = new Collector(events) });

        var last = events[^1];
        Assert.True(last.Total >= 1);
        Assert.Equal(last.Total, last.Done);
        Assert.True(last.PassStartedUtc is not null, "执行事件应携带通道开始时间");
        Assert.True(last.PassEndedUtc is not null, "最后一个事件应携带通道结束时间");
    }

    [Fact]
    public void 运行时_完成后快照保留上轮进度与字节数_空闲阶段可查()
    {
        File.WriteAllText(L("a.txt"), "aaa");
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 100, PollIntervalSec = 3600 },
            _db, retryDelays: [TimeSpan.FromMilliseconds(150)]);
        runner.Start();

        Assert.True(WaitUntil(() =>
            runner.Status.LastPassAtUtc is not null &&
            runner.Status.State == SyncTaskState.Idle &&
            runner.Status.Live!.Phase == SyncProgressPhase.Idle));

        var live = runner.Status.Live!;
        Assert.True(live.Total >= 1, "空闲后应保留上轮动作总数");
        Assert.Equal(live.Total, live.Done);
        Assert.True(live.BytesDone >= 3, "空闲后应保留上轮字节数");
        Assert.True(live.PassStartedUtc is not null && live.PassEndedUtc is not null);
    }

    [Fact]
    public void 运行时_自身写入引发的回声事件被抑制_不产生额外空轮()
    {
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 200, PollIntervalSec = 3600 },
            _db);
        var passCount = 0;
        runner.PassCompleted += (_, _) => Interlocked.Increment(ref passCount);
        runner.Start();

        Assert.True(WaitUntil(() => Volatile.Read(ref passCount) >= 1), "首轮完成");

        // 首轮写入远程会触发远程 watcher 回声；回声抑制期内不应再跑新通道
        Thread.Sleep(2500);   // 覆盖 debounce(200ms)+抑制窗(1.5s)，若无抑制这里会跑出回声轮

        // v1.7.0 起收尾时解除防抖定时器（回声清单按路径精确匹配）：
        // 3 秒内只允许首轮这 1 轮。旧实现遗留的「最多补跑一轮」口子已关闭。
        Assert.True(Volatile.Read(ref passCount) <= 1, $"回声抑制失效：3 秒内跑了 {passCount} 轮");
    }

    [Fact]
    public void 回声空轮_通道进行中的自身写入_收尾后不得再触发空扫描()
    {
        // v1.7.0 P1：通道进行中的写入事件发生在回声清单发布之前，会重新武装防抖定时器；
        // 旧实现收尾只清旗标、不解除定时器 → 每轮真实同步后约 1 秒必跟一轮全量空扫描。
        var passes = 0;
        var firstDone = new ManualResetEventSlim();
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { DebounceMs = 200, PollIntervalSec = 3600 },
            _db, null, null, _ =>
            {
                var n = Interlocked.Increment(ref passes);
                if (n == 1)
                {
                    File.WriteAllText(R("echo.txt"), "written during pass");   // 通道进行中的自身写入
                    Thread.Sleep(100);   // 保持通道存活：回声事件必须在本轮结束前到达并武装防抖定时器
                }
                firstDone.Set();
                // 与真实执行一致：受影响记录带上写入时的实际元数据（收尾时据此核实回声）
                var fi = new FileInfo(R("echo.txt"));
                return new SyncPassResult(1, 0, 0, 0, [], ["复制 本地→远程 echo.txt"],
                    AffectedFiles: [new AffectedWrite(fi.FullName, ExpectsExist: true, IsDir: false, fi.Length, fi.LastWriteTimeUtc)]);
            });

        runner.Start();
        Assert.True(firstDone.Wait(TimeSpan.FromSeconds(10)), "首轮未完成");
        Assert.True(File.Exists(R("echo.txt")), "写入应已落位");

        Thread.Sleep(2500);   // 覆盖防抖窗 + watcher 事件投递延迟

        Assert.Equal(1, Volatile.Read(ref passes));   // 旧行为 = 2（收尾后定时器到点补跑空轮）
    }

    private sealed class Collector(List<SyncPassProgress> sink) : IProgress<SyncPassProgress>
    {
        public void Report(SyncPassProgress value)
        {
            lock (sink) sink.Add(value);   // 小文件并行复制时多个线程同时上报
        }
    }
}
