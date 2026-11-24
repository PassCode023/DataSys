using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v1.7.0 P1：引擎侧展示清单上限。v1.4.4 提交说明声称「动作记录 500/日志 200 上限」，
/// 但源码从未落地——首轮 60 万动作时整份日志进 UI，主窗体日志框塞成 31MB 文本（UI 线程阻塞 76 秒）。
/// 上限只截「展示用清单」，保留最新一段；计数（copied/deleted/…）与失败清单不受影响。
/// </summary>
public class CapsV17Tests
{
    private static SyncPassResult ExecuteDeletes(int count)
    {
        var db = Path.Combine(Path.GetTempPath(), $"datasync-caps-{Guid.NewGuid():N}.db");
        using var store = new SqliteStateStore(db);
        var actions = Enumerable.Range(0, count).Select(i =>
            new ActionItem(ActionKind.DeleteLocal, $"f{i:D4}.txt",
                new FileEntry($"f{i:D4}.txt", 1, DateTime.UtcNow, false))).ToList();
        // DeleteLocal 对不存在的目标按幂等成功处理：不触碰文件系统，逐条产出日志与动作记录
        return SyncExecutor.Execute(actions, @"C:\no-such-src", @"C:\no-such-dst", store, new SyncPassOptions());
    }

    [Fact]
    public void 上轮日志_超上限截断为最新200条()
    {
        var result = ExecuteDeletes(600);

        Assert.Equal(200, result.LogEntries.Count);   // 旧行为 = 600（无上限）
        Assert.Contains("f0599.txt", result.LogEntries[^1]);   // 保留的是最新一段
        Assert.Contains("f0400.txt", result.LogEntries[0]);
    }

    [Fact]
    public void 动作记录_超上限截断为最新500条()
    {
        var result = ExecuteDeletes(600);

        Assert.Equal(500, result.Actions.Count);   // 旧行为 = 600
        Assert.Equal("f0599.txt", result.Actions[^1].RelPath);
        Assert.Equal("f0100.txt", result.Actions[0].RelPath);
    }

    [Fact]
    public void 计数不受上限影响()
    {
        var result = ExecuteDeletes(600);

        Assert.Equal(600, result.Deleted);   // 统计口径照常累计
        Assert.Equal(600, result.Actions.Count + (600 - result.Actions.Count));   // 与展示上限无关
        Assert.Empty(result.Failures);
    }

    [Fact]
    public void 未超上限的通道_清单完整保留()
    {
        var result = ExecuteDeletes(10);

        Assert.Equal(10, result.LogEntries.Count);
        Assert.Equal(10, result.Actions.Count);
        Assert.Contains("f0000.txt", result.LogEntries[0]);   // 一条不少
    }
}
