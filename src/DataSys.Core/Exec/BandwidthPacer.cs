using System.Diagnostics;

namespace DataSys.Core.Exec;

/// <summary>
/// 同步带宽限速器：按「本轮已传输字节数 / 已用时间」计算允许配额，
/// 超前则休眠补齐。粒度为每次写入调用（复制时逐 1MB 块调用）。
/// </summary>
public sealed class BandwidthPacer
{
    private readonly long _bytesPerSecond;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _granted;

    public BandwidthPacer(long bytesPerSecond)
    {
        if (bytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        _bytesPerSecond = bytesPerSecond;
    }

    /// <summary>本次写入 bytes 字节前调用；超出配额时休眠到配额允许的时刻。
    /// 并行复制下多线程共用一个实例：授予记账必须原子（丢失更新会让配额虚高、限速失效）。</summary>
    public void WaitPermitted(long bytes)
    {
        double waitMs;
        lock (_clock)
        {
            _granted += bytes;
            var allowedBytes = _clock.Elapsed.TotalSeconds * _bytesPerSecond;
            var excess = _granted - allowedBytes;
            if (excess <= 0)
                return;
            waitMs = excess / _bytesPerSecond * 1000;
        }
        if (waitMs >= 50)
            Thread.Sleep((int)Math.Min(waitMs, 5000));   // 睡眠在锁外：不阻塞其他线程记账
    }
}
