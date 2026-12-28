using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// v2.2.1：每轮同步结束在引擎日志写一行「本轮完成」小结——触发方式（启动首轮/事件触发/周期对账/
/// 手动同步/内容校验/补跑全量）、全量或增量、扫描条数、用时、复制/删除/改名/冲突/失败计数与复制字节、
/// 进程内存。只在这一轮有动作、有失败（或读不了）或耗时 ≥1 秒时写，空闲空轮不刷屏。
/// 这是真实网络盘试运行（扫描速度/轮询压力/大文件吞吐/内存）的分析数据来源。
/// </summary>
[Collection("ui-serial")]
public class PassSummaryLogV221Tests
{
    private sealed class Capture : ISyncLogger
    {
        public readonly List<string> Lines = [];
        public void Info(string message) => Lines.Add(message);
        public void Warn(string message) => Lines.Add(message);
        public void Error(string message) => Lines.Add(message);
    }

    private static SyncPassResult Pass(int scanned = 2, int copied = 0, long up = 0, long down = 0,
        int failed = 0, int scanErrors = 0, int unknown = 0)
    {
        var failures = Enumerable.Range(0, failed)
            .Select(_ => new FailedAction(new ActionItem(ActionKind.CopyToRemote, "a", null), "r")).ToList();
        var errors = Enumerable.Range(0, scanErrors).Select(_ => new ScanError("x", true, "r")).ToList();
        return new SyncPassResult(copied, 0, 0, 0, failures, [])
        {
            ScannedEntries = scanned, UpBytes = up, DownBytes = down, ScanErrors = errors, UnknownFileCount = unknown,
        };
    }

    private static string? Build(int copied = 0, long copiedBytes = 0, int failed = 0, int scanned = 2,
        double seconds = 0.3, int scanErrors = 0, int unknown = 0)
        => SyncTaskRunner.BuildPassSummaryLog("资料", "手动同步", "全量", scanned, TimeSpan.FromSeconds(seconds),
            copied, copiedBytes, 0, 0, 0, failed, scanErrors, unknown, 99_614_720);

    // ---------- 纯函数：格式与阈值 ----------

    [Fact]
    public void 摘要行_含触发方式模式扫描数用时计数与内存()
    {
        var line = Build(copied: 12, copiedBytes: 1_396_000_000, scanned: 183_420, seconds: 41.24);
        Assert.Contains("任务 资料：本轮完成（手动同步，全量）", line);
        Assert.Contains("扫描 183,420 项", line);
        Assert.Contains("用时 41.2 秒", line);
        Assert.Contains("复制 12 个共 1.3 GB", line);
        Assert.Contains("删除 0，改名 0，冲突 0，失败 0", line);
        Assert.Contains("内存 95 MB", line);   // 99,614,720 B
        Assert.DoesNotContain("[ERROR]", line);
    }

    [Fact]
    public void 摘要行_小字节用KB_B_零复制不写字节数()
    {
        Assert.Contains("复制 1 个共 8 B", Build(copied: 1, copiedBytes: 8));
        Assert.Contains("复制 1 个共 520 MB", Build(copied: 1, copiedBytes: 545_259_520));
        Assert.Contains("复制 1 个共 3.5 KB", Build(copied: 1, copiedBytes: 3_584));
        Assert.Contains("复制 0 个，", Build(seconds: 1.05));   // 零动作但有耗时长轮：写，且没有「共 X」
        Assert.Contains("复制 0 个，删除 0", Build(failed: 1));   // 失败也会写
    }

    [Fact]
    public void 摘要行_零动作短耗时返回null_长耗时或有失败才写()
    {
        Assert.Null(Build());                                    // 空轮 0.3 秒：不写
        Assert.Null(Build(seconds: 0.99));                       // 阈值 1 秒
        var longEmpty = Build(seconds: 1.2);
        Assert.NotNull(longEmpty);
        Assert.Contains("复制 0 个", longEmpty);
        Assert.Contains("用时 1.2 秒", longEmpty);
        Assert.NotNull(Build(failed: 1, seconds: 0.01));         // 有失败：再快也写
        Assert.NotNull(Build(scanErrors: 1, seconds: 0.01));     // 有读不了的目录：写
        Assert.NotNull(Build(unknown: 1, seconds: 0.01));        // 有暂时读不了的文件：写
        Assert.NotNull(Build(copied: 1, seconds: 0.01));         // 有动作：写
    }

    [Fact]
    public void 摘要行_扫描数未知时省略扫描段()
    {
        var line = Build(copied: 1, copiedBytes: 8, scanned: -1);
        Assert.DoesNotContain("扫描", line);
        Assert.Contains("本轮完成（手动同步，全量）用时", line);
    }

    [Fact]
    public void 触发方式标签_启动首轮优先_其余按来源()
    {
        Assert.Equal("启动首轮", SyncTaskRunner.PassTriggerLabel(firstPass: true, verifyContent: false, manual: true, eventSource: false, poll: false, fullPassDue: false));
        Assert.Equal("内容校验", SyncTaskRunner.PassTriggerLabel(false, verifyContent: true, manual: false, eventSource: false, poll: false, fullPassDue: false));
        Assert.Equal("手动同步", SyncTaskRunner.PassTriggerLabel(false, false, manual: true, eventSource: true, poll: false, fullPassDue: false));
        Assert.Equal("事件触发", SyncTaskRunner.PassTriggerLabel(false, false, manual: false, eventSource: true, poll: true, fullPassDue: false));
        Assert.Equal("周期对账", SyncTaskRunner.PassTriggerLabel(false, false, manual: false, eventSource: false, poll: true, fullPassDue: true));
        Assert.Equal("补跑全量", SyncTaskRunner.PassTriggerLabel(false, false, manual: false, eventSource: false, poll: false, fullPassDue: true));
        Assert.Equal("自动", SyncTaskRunner.PassTriggerLabel(false, false, manual: false, eventSource: false, poll: false, fullPassDue: false));
        Assert.Equal("增量", SyncTaskRunner.PassModeLabel(allowIncremental: true));
        Assert.Equal("全量", SyncTaskRunner.PassModeLabel(allowIncremental: false));
    }

    // ---------- 集成：真实通道把摘要写进日志 ----------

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
    public void 本轮完成日志_真实通道_启动首轮与手动触发都写入()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-passlog-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        try
        {
            var log = new Capture();
            File.WriteAllText(Path.Combine(local, "a.txt"), "alpha");
            using var runner = new SyncTaskRunner(
                new SyncTaskConfig("资料", SyncMode.ToRemote, local, remote) { DebounceMs = 200, PollIntervalSec = 3600 },
                Path.Combine(root, "state.db"), log);
            runner.Start();
            try
            {
                Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "a.txt"))
                                       && runner.Status.State == SyncTaskState.Idle), "等待启动首轮完成");

                File.WriteAllText(Path.Combine(local, "b.txt"), "beta");
                Assert.True(runner.TryTriggerNow(), "手动触发应被接受");
                Assert.True(WaitUntil(() => log.Lines.Any(l => l.Contains("（手动同步，全量）")), 5000), "手动触发的一轮应写摘要");

                var first = Assert.Single(log.Lines.Where(l => l.Contains("（启动首轮，全量）")));
                Assert.Contains("复制 1 个", first);
                Assert.Contains("扫描 1 项", first);
                Assert.Contains("内存 ", first);
                var manual = log.Lines.Last(l => l.Contains("（手动同步，全量）"));
                Assert.Contains("复制 1 个", manual);
                Assert.Contains("扫描 3 项", manual);   // 两端条目合计：本地 a.txt+b.txt + 远程已有的 a.txt
            }
            finally { runner.Stop(); }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void 本轮完成日志_零动作短耗时不写_长耗时零动作也写()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-passlog2-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        try
        {
            var log = new Capture();
            using var runner = new SyncTaskRunner(
                new SyncTaskConfig("空任务", SyncMode.Bidirectional, local, remote) { DebounceMs = 200, PollIntervalSec = 3600 },
                Path.Combine(root, "state.db"), log,
                passOverride: o =>
                {
                    Thread.Sleep(1150);   // 模拟慢扫描：零动作但耗时超 1 秒
                    return new SyncPassResult(0, 0, 0, 0, [], []) { ScannedEntries = 0 };
                });
            runner.Start();
            try
            {
                Assert.True(WaitUntil(() => log.Lines.Any(l => l.Contains("本轮完成")), 8000), "启动首轮慢扫描应写摘要");
                var line = log.Lines.Last(l => l.Contains("本轮完成"));
                Assert.Contains("（启动首轮，全量）", line);
                Assert.Contains("复制 0 个", line);
                Assert.Contains("扫描 0 项", line);
            }
            finally { runner.Stop(); }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
