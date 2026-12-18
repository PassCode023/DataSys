using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>v2.0.0 S5-b：累计=本次运行以来的合计，界面有口径说明，可手动清零且清零后继续累加。</summary>
[Collection("ui-serial")]
public class TotalsResetTests
{
    /// <summary>轮询等待条件成立（与 SyncTaskRunnerTests 同口径）。</summary>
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
    public void 累计清零_计数归零_后续同步继续累加()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-totals-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var configPath = Path.Combine(root, "tasks.json");
        TaskConfigStore.Save(configPath, [new SyncTaskConfig("累计任务", SyncMode.Bidirectional, local, remote)]);
        var orchestrator = new SyncOrchestrator(configPath, Path.Combine(root, "state"));
        try
        {
            orchestrator.StartAll();
            File.WriteAllText(Path.Combine(local, "a.txt"), new string('x', 100));
            var runner = orchestrator.Find("累计任务")!;
            Assert.True(WaitUntil(() => runner.Status.LastSummary?.Copied >= 1), "等待首轮复制");
            Assert.Equal(1, runner.Status.Live.Totals.Copied);

            runner.ResetTotals();
            Assert.Equal(0, runner.Status.Live.Totals.Copied);

            File.WriteAllText(Path.Combine(local, "b.txt"), new string('y', 100));
            Assert.True(WaitUntil(() => runner.Status.Live.Totals.Copied >= 1), "清零后继续累加");
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 结果明细窗_有口径说明与清零按钮()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var form = DesignSize.Form(new SyncResultForm());
            Assert.Contains("本次运行以来", SyncResultForm.TotalsCaption);
            Assert.Contains("重启后清零", SyncResultForm.TotalsCaption);
            Assert.Equal("清零", form.ResetTotalsButton.Text);
        });
    }
}
