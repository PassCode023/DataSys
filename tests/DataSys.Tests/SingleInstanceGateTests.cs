using DataSys.App;

namespace DataSys.Tests;

/// <summary>单实例门：退出释放后新实例可立即接管（用户实测：退出后 2~3 秒才能重开）；放弃互斥体视为获得。</summary>
public class SingleInstanceGateTests
{
    private static string GateName() => @"Local\datasync-test-" + Guid.NewGuid().ToString("N");

    /// <summary>互斥体线程仿射：另一个"实例"= 独立线程持有门并保持存活，直到释放。</summary>
    private sealed class OtherThreadOwner : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _acquired = new(false);
        private readonly ManualResetEventSlim _release = new(false);

        public OtherThreadOwner(SingleInstanceGate gate, TimeSpan timeout)
        {
            _thread = new Thread(() =>
            {
                Owned = gate.TryAcquire(timeout);
                _acquired.Set();
                _release.Wait();   // 持有期间线程保持存活（线程退出会放弃互斥体，干扰断言）
                gate.Dispose();    // 在获取线程内释放（满足线程仿射）
            });
            _thread.Start();
            _acquired.Wait();
        }

        public bool Owned { get; private set; }

        public void Dispose()
        {
            _release.Set();
            _thread.Join(3000);
            _acquired.Dispose();
            _release.Dispose();
        }
    }

    [Fact]
    public void 获得后_第二个门在超时内获取失败()
    {
        var name = GateName();
        using var g1 = new SingleInstanceGate(name);
        using var owner = new OtherThreadOwner(g1, TimeSpan.FromSeconds(1));
        Assert.True(owner.Owned);

        using var g2 = new SingleInstanceGate(name);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var attempt = new OtherThreadOwner(g2, TimeSpan.FromMilliseconds(300));
        Assert.False(attempt.Owned);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(250), "应等待给定超时");
    }

    [Fact]
    public void 释放后_新门立即获取成功()
    {
        var name = GateName();
        var g1 = new SingleInstanceGate(name);
        using var owner = new OtherThreadOwner(g1, TimeSpan.FromSeconds(1));
        Assert.True(owner.Owned);
        owner.Dispose();   // 模拟退出：立即释放，不等进程收尾

        using var g2 = new SingleInstanceGate(name);
        using var attempt = new OtherThreadOwner(g2, TimeSpan.FromMilliseconds(50));
        Assert.True(attempt.Owned, "释放后新实例应可立即接管");
    }

    [Fact]
    public void 上任持有者异常终止_放弃的互斥体视为获得()
    {
        var name = GateName();
        using var holder = new System.Threading.Mutex(false, name);
        var t = new Thread(() => holder.WaitOne());
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(2)));
        Thread.Sleep(100);   // 确保线程终止、互斥体进入被放弃状态

        using var g = new SingleInstanceGate(name);
        using var attempt = new OtherThreadOwner(g, TimeSpan.FromSeconds(1));
        Assert.True(attempt.Owned, "放弃的互斥体应视为获得");
    }
}
