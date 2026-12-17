using DataSys.App;
using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>v2.0.0 S3 阶段一（runner 级）：IncrementalSync 开启时，事件触发的通道显示
/// 「增量：重扫 N/M 个目录」，手动/首轮通道为全量（无说明）。回退时说明也不出现（产出同构）。</summary>
[Collection("ui-serial")]
public class IncrementalRunnerTests
{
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

    [Fact]
    public void 事件通道显示增量说明_手动通道为全量()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-incr-run-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var configPath = Path.Combine(root, "tasks.json");
        TaskConfigStore.Save(configPath,
        [
            new SyncTaskConfig("增量任务", SyncMode.Bidirectional, local, remote)
            {
                DebounceMs = 300,
                PollIntervalSec = 300,   // 监听可用时自适应下限也是 300s：测试窗口内不会有轮询掺进来
                IncrementalSync = true,
            },
        ]);
        var orchestrator = new SyncOrchestrator(configPath, Path.Combine(root, "state"));
        try
        {
            var notes = new List<string?>();
            orchestrator.PassCompleted += (_, e) => { lock (notes) notes.Add(e.Summary.ScanNote); };

            orchestrator.StartAll();
            // 首轮：手动预置触发 → 全量（无说明）
            Assert.True(WaitUntil(() => notes.Count >= 1), "等待首轮通道");
            Assert.True(WaitUntil(() => orchestrator.Find("增量任务")!.Status.State != SyncTaskState.Syncing));
            Assert.Null(notes[0]);

            // 事件触发 → 增量说明出现
            File.WriteAllText(Path.Combine(local, "new.txt"), "hello incremental");
            Assert.True(WaitUntil(() =>
            {
                var runner = orchestrator.Find("增量任务")!;
                return runner.Status.LastSummary?.Copied >= 1 && runner.Status.LastSummary!.ScanNote is not null;
            }), "事件通道应产出增量说明");
            Assert.Contains("增量", orchestrator.Find("增量任务")!.Status.LastSummary!.ScanNote);

            // 手动触发 → 全量（无说明）
            orchestrator.Find("增量任务")!.TriggerNow();
            Assert.True(WaitUntil(() =>
            {
                lock (notes)
                    return notes.Count >= 3 && notes[^1] is null;
            }), "手动通道应为全量（无增量说明）");
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 增量关闭时_事件通道也不出增量说明()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-incr-off-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var configPath = Path.Combine(root, "tasks.json");
        TaskConfigStore.Save(configPath,
        [
            new SyncTaskConfig("关增量任务", SyncMode.Bidirectional, local, remote)
            {
                DebounceMs = 300,
                PollIntervalSec = 300,
                IncrementalSync = false,   // 默认关
            },
        ]);
        var orchestrator = new SyncOrchestrator(configPath, Path.Combine(root, "state"));
        try
        {
            orchestrator.StartAll();
            Assert.True(WaitUntil(() => orchestrator.Find("关增量任务")!.Status.LastSummary is not null), "等待首轮");
            File.WriteAllText(Path.Combine(local, "a.txt"), "x");
            Assert.True(WaitUntil(() => orchestrator.Find("关增量任务")!.Status.LastSummary?.Copied >= 1), "等待事件通道");
            Assert.Null(orchestrator.Find("关增量任务")!.Status.LastSummary!.ScanNote);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
