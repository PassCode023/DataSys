using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v1.7.0 P3：对账间隔自适应。FileSystemWatcher 已被证明能收到变更（收到过事件且未出错）时，
/// 周期对账从配置间隔拉长到下限 5 分钟——事件触达是实时路径，对账只是兜底；
/// 监听不可用/未证明（网盘映射盘收不到通知）时保持配置间隔不变。
/// </summary>
public class AdaptivePollV17Tests
{
    // ---------- 纯函数 ----------

    [Fact]
    public void 有效监听_间隔拉长到下限300秒()
    {
        Assert.Equal(300, SyncTaskRunner.EffectivePollIntervalSec(true, 5));
        Assert.Equal(300, SyncTaskRunner.EffectivePollIntervalSec(true, 30));
        Assert.Equal(300, SyncTaskRunner.EffectivePollIntervalSec(true, 1));
    }

    [Fact]
    public void 有效监听_配置大于下限时_用配置值()
    {
        Assert.Equal(400, SyncTaskRunner.EffectivePollIntervalSec(true, 400));
        Assert.Equal(3600, SyncTaskRunner.EffectivePollIntervalSec(true, 3600));
    }

    [Fact]
    public void 监听未证明或不可用_保持配置间隔()
    {
        Assert.Equal(5, SyncTaskRunner.EffectivePollIntervalSec(false, 5));
        Assert.Equal(30, SyncTaskRunner.EffectivePollIntervalSec(false, 30));
        Assert.Equal(1, SyncTaskRunner.EffectivePollIntervalSec(false, 1));
    }

    // ---------- 运行时接线 ----------

    [Fact]
    public void 运行时_收到过监听事件_下一轮对账间隔拉长_未收到时保持配置()
    {
        var local = Path.Combine(Path.GetTempPath(), $"datasync-poll-{Guid.NewGuid():N}-l");
        var remote = Path.Combine(Path.GetTempPath(), $"datasync-poll-{Guid.NewGuid():N}-r");
        var db = Path.Combine(Path.GetTempPath(), $"datasync-poll-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        try
        {
            // 首轮空通道：完成时两端都没证明过监听 → 间隔保持配置值
            using (var runner = new SyncTaskRunner(
                new SyncTaskConfig("t", SyncMode.Bidirectional, local, remote)
                {
                    DebounceMs = 100,
                    PollIntervalSec = 2,
                }, db))
            {
                runner.Start();
                Assert.True(WaitIdle(runner), "首轮未完成");
                Assert.Equal(2, runner.CurrentPollIntervalSec);   // 未证明监听 → 配置值

                // 写入触发事件：本地侧证明监听可用；随后回声轮/真实轮让远端同样收到事件
                File.WriteAllText(Path.Combine(local, "poll.txt"), "x");
                Assert.True(WaitUntil(() => runner.WatchersProvenAlive, timeoutMs: 8000),
                    "两端应通过真实事件证明监听可用");
                // 间隔在对账相位重置时生效：远端事件可能晚于上一轮的 ResetPollPhase 投递，
                // 触发一轮再等它落定到 300（数据不足时拉长不会发生，这正是要防的误断言）
                runner.TriggerNow();
                Assert.True(WaitUntil(() => runner.CurrentPollIntervalSec == 300, timeoutMs: 8000),
                    "已证明监听后的下一轮对账间隔应拉长到 300s 下限");
            }
        }
        finally
        {
            try { Directory.Delete(local, true); } catch { }
            try { Directory.Delete(remote, true); } catch { }
            try { File.Delete(db); } catch { }
        }
    }

    private static bool WaitIdle(SyncTaskRunner runner, int timeoutMs = 15000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (runner.Status.State == SyncTaskState.Idle) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }
}
