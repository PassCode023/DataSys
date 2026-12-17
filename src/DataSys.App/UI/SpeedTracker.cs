namespace DataSys.App.UI;

/// <summary>同步速度的滑动窗口采样（v2.0.0 S5-c）：保留最近 5 秒样本，文件/秒、上行、下行
/// 三个数字同一口径，替代旧版「通道开始以来平均」+「相邻刷新瞬时差」两套算法。
/// 计数回落（新一轮通道重新计数）按 0 计，不出现负速率。时钟可注入（测试用）。</summary>
internal sealed class SpeedTracker
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private readonly Func<DateTime> _utcNow;
    private readonly List<(DateTime Utc, long Done, long BytesDone, long Up, long Down)> _samples = [];

    public SpeedTracker(Func<DateTime>? utcNow = null) => _utcNow = utcNow ?? (() => DateTime.UtcNow);

    public void Sample(long done, long bytesDone, long bytesUp, long bytesDown)
    {
        var now = _utcNow();
        _samples.Add((now, done, bytesDone, bytesUp, bytesDown));
        _samples.RemoveAll(s => now - s.Utc > Window);
    }

    /// <summary>窗口内速率；样本 &lt;2 个或跨度 &lt;1 秒返回 null——启动初期不显示，避免瞎猜。</summary>
    public (double FilesPerSec, double UpBytesPerSec, double DownBytesPerSec)? Rates()
    {
        if (_samples.Count < 2) return null;
        (var first, var last) = (_samples[0], _samples[^1]);
        var dt = (last.Utc - first.Utc).TotalSeconds;
        if (dt < 1) return null;
        double Clamp(long delta) => Math.Max(0, delta) / dt;   // 通道重启计数回落 → 0
        return (Clamp(last.Done - first.Done), Clamp(last.Up - first.Up), Clamp(last.Down - first.Down));
    }

    public void Reset() => _samples.Clear();
}
