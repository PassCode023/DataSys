using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

public class SyncOrchestratorTests : IDisposable
{
    private readonly string _cfgPath = Path.Combine(Path.GetTempPath(), $"datasync-orch-{Guid.NewGuid():N}.json");
    private readonly string _stateDir = Path.Combine(Path.GetTempPath(), $"datasync-orch-{Guid.NewGuid():N}");
    private readonly string _la = MkDir(), _ra = MkDir(), _lb = MkDir(), _rb = MkDir();

    private static string MkDir()
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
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

    [Fact]
    public void 启动全部已启用任务_禁用任务不启动_重载生效()
    {
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.Bidirectional, _la, _ra),
            new("B", SyncMode.ToRemote, _lb, _rb) { Enabled = false },
        ]);
        using var orch = new SyncOrchestrator(_cfgPath, _stateDir);

        orch.StartAll();
        File.WriteAllText(Path.Combine(_la, "a.txt"), "A");
        File.WriteAllText(Path.Combine(_lb, "b.txt"), "B");

        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_ra, "a.txt"))), "启用任务应运行");
        Thread.Sleep(800);
        Assert.False(File.Exists(Path.Combine(_rb, "b.txt")), "禁用任务不应运行");

        // 重载：A 改为禁用，B 改为启用
        TaskConfigStore.Save(_cfgPath,
        [
            new("A", SyncMode.Bidirectional, _la, _ra) { Enabled = false },
            new("B", SyncMode.ToRemote, _lb, _rb),
        ]);
        orch.Reload();

        File.WriteAllText(Path.Combine(_lb, "b2.txt"), "B2");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_rb, "b2.txt"))), "重载后新启用任务应运行");
        File.WriteAllText(Path.Combine(_la, "a2.txt"), "A2");
        Thread.Sleep(800);
        Assert.False(File.Exists(Path.Combine(_ra, "a2.txt")), "重载后禁用任务应停止");
    }

    public void Dispose()
    {
        foreach (var d in new[] { _la, _ra, _lb, _rb })
            try { Directory.Delete(d, true); } catch { }
        try { File.Delete(_cfgPath); } catch { }
        try { Directory.Delete(_stateDir, true); } catch { }
    }
}
