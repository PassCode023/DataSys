using DataSys.App;

namespace DataSys.Tests;

/// <summary>v1.7.6（P2 整改）：托盘失败告警按「失败集合是否变化」去重（旧实现每轮通道都弹，
/// 持续失败的文件按退避节奏反复打扰）；托盘悬停提示补上「N 项待重试」（旧实现只认通道级错误，
/// 有待重试项时托盘仍显示「全部空闲」，与任务列表的橙色矛盾）。</summary>
public class TrayNotifyTests
{
    // ---------- 失败签名（气泡去重依据） ----------

    [Fact]
    public void 失败签名_同一批失败反复重试_签名不变()
    {
        var a = TrayContext.BuildFailureSignature([("任务一", 3), ("任务二", 1)]);
        var b = TrayContext.BuildFailureSignature([("任务一", 3), ("任务二", 1)]);
        Assert.Equal(a, b);
        Assert.Equal(a, TrayContext.BuildFailureSignature([("任务二", 1), ("任务一", 3)]));   // 顺序无关
    }

    [Fact]
    public void 失败签名_新增一个失败文件后_签名变化()
    {
        var before = TrayContext.BuildFailureSignature([("任务", 1)]);
        var after = TrayContext.BuildFailureSignature([("任务", 2)]);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public void 失败签名_全部清零_为空串()
    {
        Assert.Equal("", TrayContext.BuildFailureSignature([("任务", 0)]));
        Assert.Equal("", TrayContext.BuildFailureSignature([]));
    }

    // ---------- 托盘悬停提示 ----------

    [Fact]
    public void 托盘提示_有待重试任务时不得显示全部空闲()
    {
        var text = TrayContext.BuildTooltip(syncingCount: 0, hasError: false,
            pendingRetryTasks: 1, pendingRetryItems: 3, done: 0, total: 0, taskCount: 2);
        Assert.Contains("待重试", text);
        Assert.Contains("3", text);
        Assert.DoesNotContain("全部空闲", text);
    }

    [Fact]
    public void 托盘提示_同步中与错误与空闲_原有文案不变()
    {
        Assert.Contains("2/5", TrayContext.BuildTooltip(1, false, 0, 0, done: 2, total: 5, taskCount: 3));
        Assert.Contains("同步中", TrayContext.BuildTooltip(2, false, 1, 1, done: 0, total: 0, taskCount: 4));
        Assert.Contains("异常", TrayContext.BuildTooltip(0, true, 0, 0, done: 0, total: 0, taskCount: 2));
        Assert.Contains("全部空闲", TrayContext.BuildTooltip(0, false, 0, 0, done: 0, total: 0, taskCount: 2));
    }

    // ---------- v1.8.1：全部立即同步的暂停提示（旧实现对暂停任务静默空操作） ----------

    [Fact]
    public void 全部立即同步暂停提示_指明数量与恢复动作()
    {
        var one = TrayCommands.BuildSyncNowPausedHint(1);
        Assert.Contains("1", one);
        Assert.Contains("已暂停", one);
        Assert.Contains("恢复", one);

        Assert.StartsWith("2 个任务已暂停", TrayCommands.BuildSyncNowPausedHint(2));
    }

    // ---------- v1.8.1：配置损坏备份文件的定位（有备份必须提示用户，不再无声清空任务列表） ----------

    [Fact]
    public void 配置损坏备份_能定位最新备份_无备份返回空()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"datasync-traynotify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Null(TrayContext.FindCorruptedConfigBackup(dir));   // 无备份

            var old = Path.Combine(dir, "tasks.json.bad-20260101-000000");
            var newer = Path.Combine(dir, "tasks.json.bad-20260202-000000");
            File.WriteAllText(old, "{}");
            File.WriteAllText(newer, "{}");
            Assert.Equal(newer, TrayContext.FindCorruptedConfigBackup(dir));   // 取最新一份
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
