using DataSys.App.UI;
using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v2.1 B3：实时进度——引擎字节总量/文件内进度、节流判定、FlatProgressBar 三态、
/// 进度信息行纯函数、任务列表进度列与采集端收尾定稿。
/// </summary>
public class ProgressV21Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-progv21-{Guid.NewGuid():N}");

    private sealed class Capture : IProgress<SyncPassProgress>
    {
        public List<SyncPassProgress> Events { get; } = [];
        public void Report(SyncPassProgress value) { lock (Events) Events.Add(value); }
    }

    private static string W(string root, string rel, byte[] bytes)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        return full;
    }

    [Fact]
    public void 文件内进度节流_百毫秒或拷完才上报()
    {
        Assert.False(SyncExecutor.ShouldEmitFileProgress(512, 1024, TimeSpan.FromMilliseconds(50)));
        Assert.True(SyncExecutor.ShouldEmitFileProgress(512, 1024, TimeSpan.FromMilliseconds(100)));
        Assert.True(SyncExecutor.ShouldEmitFileProgress(1024, 1024, TimeSpan.Zero));   // 块完成必报
    }

    [Fact]
    public void 执行阶段_BytesTotal只计复制文件_大文件上报文件内进度且单调到总量()
    {
        var local = Path.Combine(_root, "L");
        var remote = Path.Combine(_root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var bigBytes = new byte[5 * 1024 * 1024 + 123];   // >4MB：串行路径（有文件内进度）
        var smallBytes = new byte[7];                      // ≤4MB：并行/小文件
        var big = W(local, "big.bin", bigBytes);
        var small = W(local, "small.txt", smallBytes);
        var old = W(remote, "old.txt", [1, 2, 3]);         // 删除动作：不计字节
        _ = big;
        _ = small;
        _ = old;
        using var store = new SqliteStateStore(Path.Combine(_root, "state.db"));
        var capture = new Capture();
        long expectedTotal = bigBytes.Length + smallBytes.Length;

        var result = SyncExecutor.Execute(
        [
            new ActionItem(ActionKind.CopyToRemote, "big.bin",
                new FileEntry("big.bin", bigBytes.Length, DateTime.UtcNow, false)),
            new ActionItem(ActionKind.CopyToRemote, "small.txt",
                new FileEntry("small.txt", smallBytes.Length, DateTime.UtcNow, false)),
            new ActionItem(ActionKind.DeleteRemote, "old.txt"),
        ], local, remote, store, new SyncPassOptions { Progress = capture, VerifyAfterCopy = false });

        Assert.Equal(2, result.Copied);
        Assert.Empty(result.Failures);
        Assert.All(capture.Events, e => Assert.Equal(expectedTotal, e.BytesTotal));
        var fileEvents = capture.Events.Where(e => e.CurrentBytesTotal > 0).ToList();
        Assert.NotEmpty(fileEvents);
        Assert.All(fileEvents, e => Assert.Equal(bigBytes.Length, e.CurrentBytesTotal));
        Assert.True(fileEvents.Zip(fileEvents.Skip(1), (a, b) => b.CurrentBytesDone >= a.CurrentBytesDone).All(x => x),
            "文件内进度必须单调不减");
        Assert.Equal(bigBytes.Length, fileEvents[^1].CurrentBytesDone);
        Assert.Equal(expectedTotal, capture.Events[^1].BytesDone);
        Assert.Equal(expectedTotal, capture.Events[^1].BytesTotal);
    }

    [Fact]
    public void FlatProgressBar_确定进度比例_不确定动画按帧流动且周期循环()
    {
        var track = new RectangleF(0, 0, 100, 8);

        Assert.Equal(RectangleF.Empty, FlatProgressBar.FillRectangle(track, 0, 100, false, 0));
        Assert.Equal(RectangleF.Empty, FlatProgressBar.FillRectangle(track, 50, 0, false, 0));
        Assert.Equal(50f, FlatProgressBar.FillRectangle(track, 50, 100, false, 0).Width);
        Assert.Equal(100f, FlatProgressBar.FillRectangle(track, 150, 100, false, 0).Width);

        var f0 = FlatProgressBar.FillRectangle(track, 10, 100, true, frame: 5);
        var f10 = FlatProgressBar.FillRectangle(track, 10, 100, true, frame: 15);
        var f20 = FlatProgressBar.FillRectangle(track, 10, 100, true, frame: 25);
        var again = FlatProgressBar.FillRectangle(track, 10, 100, true, frame: 5 + FlatProgressBar.AnimationPeriod);
        Assert.True(f0.Width > 0 && f10.Width > 0 && f20.Width > 0);
        Assert.True(f0.X != f10.X || f10.X != f20.X, "不同动画帧的流动段位置应不同");
        Assert.Equal(f0, again);   // 帧号按周期循环
        foreach (var r in new[] { f0, f10, f20 })
        {
            Assert.True(r.Left >= track.Left && r.Right <= track.Right + 0.01f, "流动段不得越出轨道");
        }
    }

    [Fact]
    public void FlatProgressBar_控件三态属性与动画帧注入() => LayoutGateTests.StaRun(() =>
    {
        using var bar = new FlatProgressBar { Width = 200 };
        bar.Maximum = 1000;
        bar.Value = 420;
        Assert.Equal(1000, bar.Maximum);
        Assert.Equal(420, bar.Value);
        Assert.False(bar.Indeterminate);
        bar.Indeterminate = true;
        Assert.True(bar.Indeterminate);
        bar.AnimationFrame = 17;
        Assert.Equal(17, bar.AnimationFrame);
        bar.Indeterminate = false;
        Assert.False(bar.Indeterminate);
    });

    [Fact]
    public void 进度信息行_执行扫描校验空闲与错误各阶段文案()
    {
        var liveExecute = new LiveProgress(SyncProgressPhase.Execute, Total: 10, Done: 4,
            CurrentItem: "a.bin", RecentLog: [], Failures: [],
            BytesDone: 2 * 1024 * 1024, BytesTotal: 4 * 1024 * 1024);
        var sync = new SyncTaskStatus(SyncTaskState.Syncing, null, null, liveExecute);
        Assert.Equal("已完成 4/10 · 50% · 2.0 MB / 4.0 MB",
            MainForm.BuildProgressInfo(sync));
        Assert.Equal("已完成 4/10 · 50% · 2.0 MB / 4.0 MB · 速度：1.0 文件/秒 · 预计剩余约 5 秒",
            MainForm.BuildProgressInfo(sync, "速度：1.0 文件/秒", "预计剩余约 5 秒"));

        var scan = new SyncTaskStatus(SyncTaskState.Syncing, null, null,
            new LiveProgress(SyncProgressPhase.Scan, 0, 0, null, [], [], ScannedItems: 1234));
        Assert.Equal("已扫描 1,234 项 · 3,200 项/秒", MainForm.BuildProgressInfo(scan, "3,200 项/秒"));

        var verify = new SyncTaskStatus(SyncTaskState.Syncing, null, null,
            new LiveProgress(SyncProgressPhase.Diff, 0, 0, null, [], [], ScannedItems: 1234) { PhaseTotal = 5000 });
        Assert.Equal("全量内容校验：已校验 1,234/5,000 个文件", MainForm.BuildProgressInfo(verify));

        var diff = new SyncTaskStatus(SyncTaskState.Syncing, null, null,
            new LiveProgress(SyncProgressPhase.Diff, 0, 0, null, [], [], ScannedItems: 7));
        Assert.Equal("比对校验中：已校验 7 个文件", MainForm.BuildProgressInfo(diff));

        var start = new DateTime(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc);
        var summary = new SyncPassSummary(start, 1, 0, 0, 0, 0, ["x"], "增量：重扫 1/3 个目录");
        var idle = new SyncTaskStatus(SyncTaskState.Idle, start, summary,
            new LiveProgress(SyncProgressPhase.Idle, 1, 1, null, [], [],
                BytesDone: 1024, PassStartedUtc: start, PassEndedUtc: start.AddSeconds(1.5)));
        var idleText = MainForm.BuildProgressInfo(idle);
        Assert.Contains("增量：重扫 1/3 个目录。", idleText);
        Assert.Contains("上轮同步：完成 1/1，用时 1.5 秒，共 1.0 KB", idleText);
        Assert.Contains("（复制 1，删除 0，改名 0，冲突 0，失败 0）", idleText);

        var err = new SyncTaskStatus(SyncTaskState.Error, null, null, LiveProgress.Empty, "根目录不可达");
        Assert.Equal("根目录不可达", MainForm.BuildProgressInfo(err));
        var paused = new SyncTaskStatus(SyncTaskState.Paused, null, null, LiveProgress.Empty);
        Assert.Equal("已暂停", MainForm.BuildProgressInfo(paused));
    }

    [Fact]
    public void 任务列表进度列文本_有字节总量或仅文件数或未知或非同步中()
    {
        SyncTaskStatus Syncing(LiveProgress live) => new(SyncTaskState.Syncing, null, null, live);

        var bytes = Syncing(new LiveProgress(SyncProgressPhase.Execute, 4, 2, null, [], [],
            BytesDone: 2 * 1024 * 1024, BytesTotal: 4 * 1024 * 1024));
        Assert.Equal("50% · 2.0/4.0 MB", MainForm.FormatProgressCell(bytes));

        var files = Syncing(new LiveProgress(SyncProgressPhase.Execute, 10, 4, null, [], []));
        Assert.Equal("40% · 4/10", MainForm.FormatProgressCell(files));

        var unknown = Syncing(new LiveProgress(SyncProgressPhase.Scan, 0, 0, null, [], []));
        Assert.Equal("同步中", MainForm.FormatProgressCell(unknown));

        Assert.Equal("—", MainForm.FormatProgressCell(new SyncTaskStatus(SyncTaskState.Idle, null, null, LiveProgress.Empty)));
        Assert.Equal("—", MainForm.FormatProgressCell(null));
    }

    [Fact]
    public void 同步通道收尾_BytesTotal定稿为BytesDone()
    {
        var local = Path.Combine(_root, "L2");
        var remote = Path.Combine(_root, "R2");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        File.WriteAllBytes(Path.Combine(local, "a.bin"), new byte[2048]);
        var config = new SyncTaskConfig("进度定稿", SyncMode.ToRemote, local, remote)
        {
            DebounceMs = 200,
            PollIntervalSec = 3600,
        };
        using var runner = new SyncTaskRunner(config, Path.Combine(_root, "state2", "state.db"));
        try
        {
            runner.Start();
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "a.bin"))
                                         && runner.Status.State == SyncTaskState.Idle
                                         && runner.Status.Live is { BytesDone: > 0 }), "等待首轮同步完成");
            var live = runner.Status.Live!;
            Assert.Equal(live.BytesDone, live.BytesTotal);
            Assert.Equal(-1, live.CurrentBytesDone);
            Assert.Equal(-1, live.CurrentBytesTotal);
        }
        finally
        {
            runner.Stop();
        }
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

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}
