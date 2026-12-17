using DataSys.App.UI;

namespace DataSys.Tests;

/// <summary>v2.0.0 S5-c：速度三数字（文件/秒、上行、下行）统一为最近 5 秒滑动窗口；
/// 样本不足不显示；计数回落按零计不出现负速率；窗口滑出旧样本。</summary>
public class SpeedTrackerTests
{
    private static DateTime T(int sec) => new(2026, 12, 17, 12, 0, sec, DateTimeKind.Utc);

    [Fact]
    public void 窗口内速率_按首尾样本差计算()
    {
        var now = T(0);
        var t = new SpeedTracker(() => now);
        t.Sample(0, 0, 0, 0);
        now = T(2);
        t.Sample(20, 2 << 20, 1 << 20, 0);
        var r = t.Rates();
        Assert.NotNull(r);
        Assert.Equal(10, r!.Value.FilesPerSec, 1);
        Assert.Equal((1 << 20) / 2.0, r.Value.UpBytesPerSec, 1);
        Assert.Equal(0, r.Value.DownBytesPerSec, 1);
    }

    [Fact]
    public void 样本不足或跨度太短_返回null不显示()
    {
        var now = T(0);
        var t = new SpeedTracker(() => now);
        Assert.Null(t.Rates());                 // 无样本
        t.Sample(1, 1, 0, 0);
        Assert.Null(t.Rates());                 // 只有 1 个样本
        t.Sample(2, 2, 0, 0);
        Assert.Null(t.Rates());                 // 跨度 < 1 秒
    }

    [Fact]
    public void 超过五秒的旧样本_滑出窗口不参与计算()
    {
        var now = T(0);
        var t = new SpeedTracker(() => now);
        t.Sample(0, 0, 0, 0);
        now = T(6);                             // 首样本已在窗口外
        t.Sample(10, 10, 0, 0);
        Assert.Null(t.Rates());                 // 窗口内样本不足 2 个
        now = T(7);
        t.Sample(20, 20, 0, 0);
        var r = t.Rates();
        Assert.NotNull(r);
        Assert.Equal(10, r!.Value.FilesPerSec, 0.01);   // 窗口内 6s→7s：1 秒差 10 个
    }

    [Fact]
    public void 计数回落_按零计不出现负速率_新通道重新爬升()
    {
        var now = T(0);
        var t = new SpeedTracker(() => now);
        t.Sample(100, 100, 100, 100);
        now = T(2);
        t.Sample(3, 3, 3, 3);                   // 新一轮通道：计数从 3 重新开始
        var r = t.Rates();
        Assert.NotNull(r);
        Assert.Equal(0, r!.Value.UpBytesPerSec, 1);     // 负差值钳到 0
        Assert.Equal(0, r.Value.FilesPerSec, 1);
    }

    [Fact]
    public void Reset_清空全部样本()
    {
        var now = T(0);
        var t = new SpeedTracker(() => now);
        t.Sample(0, 0, 0, 0);
        t.Reset();
        Assert.Null(t.Rates());
    }
}
