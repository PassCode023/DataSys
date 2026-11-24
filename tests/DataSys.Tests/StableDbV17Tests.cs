using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v1.7.0 P0：状态库稳定命名 + 旧库迁移。
/// 旧实现用 string.GetHashCode() 拼库文件名——.NET Core 每进程随机，
/// 每次重启都换一个空库：单向模式把目标端已有文件全部另存冲突副本再重拷，
/// 双向模式把停机期间的删除复活（两进程受控复现已确认）。
/// </summary>
public class StableDbV17Tests : IDisposable
{
    private readonly string _home = MkDir("home");
    private readonly string _src = MkDir("src");
    private readonly string _dst = MkDir("dst");
    private readonly string _cfgPath;

    private static string MkDir(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-v17-{tag}-{Guid.NewGuid():N}");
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

    public StableDbV17Tests()
    {
        _cfgPath = Path.Combine(_home, "tasks.json");
    }

    /// <summary>启动一个编排器，跑完首轮后返回期间产生的状态库文件名。</summary>
    private string[] RunOnce(SyncMode mode, string taskName = "评估任务")
    {
        TaskConfigStore.Save(_cfgPath, [new SyncTaskConfig(taskName, mode, _src, _dst)
        {
            DebounceMs = 100,
            PollIntervalSec = 3600,
        }]);
        using var orch = new SyncOrchestrator(_cfgPath, Path.Combine(_home, "state"),
            new DataSys.Core.Logging.FileSyncLogger(Path.Combine(_home, "logs")));
        orch.StartAll();
        var runner = orch.Tasks[0];
        var deadline = Environment.TickCount64 + 15000;
        while (Environment.TickCount64 < deadline)
        {
            var s = runner.Status;
            if (s.State == SyncTaskState.Idle && s.LastSummary is not null)
                return Directory.GetFiles(Path.Combine(_home, "state"), "*.db").Select(Path.GetFileName).ToArray();
            Thread.Sleep(200);
        }
        var logContent = "";
        try
        {
            foreach (var f in Directory.GetFiles(Path.Combine(_home, "logs"), "*.log"))
                logContent += File.ReadAllText(f);
        }
        catch { /* 日志读不到就不附 */ }
        Assert.True(false, $"首轮未完成 state={runner.Status.State} phase={runner.Status.Live?.Phase} 日志：{logContent}");
        return [];
    }

    [Fact]
    public void 同一任务_两次启动_复用同一个状态库文件()
    {
        File.WriteAllText(Path.Combine(_src, "a.txt"), "content A");

        var first = RunOnce(SyncMode.ToRemote);
        var second = RunOnce(SyncMode.ToRemote);

        var dbFiles = Directory.GetFiles(Path.Combine(_home, "state"), "*.db").Select(Path.GetFileName).ToArray();
        var single = Assert.Single(dbFiles);
        Assert.Equal(first.Single(), single);
        Assert.Equal(second.Single(), single);
    }

    [Fact]
    public void 重启后_基线复用_目标端已有相同文件不再另存冲突副本()
    {
        // 第一轮：a.txt 同步到远程
        File.WriteAllText(Path.Combine(_src, "a.txt"), "content A");
        RunOnce(SyncMode.ToRemote);
        Assert.True(File.Exists(Path.Combine(_dst, "a.txt")));

        // 「重启」：目标端文件保持原样（mtime 未动），再启动一轮
        var mtime = File.GetLastWriteTimeUtc(Path.Combine(_dst, "a.txt"));
        RunOnce(SyncMode.ToRemote);

        // 旧缺陷：基线丢失 → 目标端文件被当成「自建」，另存冲突副本再覆盖
        Assert.False(File.GetLastWriteTimeUtc(Path.Combine(_dst, "a.txt")) != mtime && !File.Exists(Path.Combine(_dst, "a.txt")),
            "不应替换目标端文件");
        Assert.Empty(Directory.GetFiles(_dst, "*.conflict-*"));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(Path.Combine(_dst, "a.txt")));
    }

    [Fact]
    public void 稳定戳_同一任务名恒定_不同任务名不同()
    {
        var a1 = SyncOrchestrator.StableDbStamp("备份任务");
        var a2 = SyncOrchestrator.StableDbStamp("备份任务");
        var b = SyncOrchestrator.StableDbStamp("其他任务");

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.Matches("^[0-9A-F]{8}$", a1);   // 8 个十六进制字符，可作文件名
    }

    /// <summary>构造可区分「基线在场/基线丢失」的场景：两端同名文件，源端已改成 v2、
    /// 目标端还是 v1。基线健康 → 源端 Changed+目标 Unchanged → 静默升级，无冲突副本；
    /// 基线丢失 → 两端互为「新建」且内容不同 → 目标端被另存冲突副本。</summary>
    private (string Src, string Dst) SeedTwoSidedFile(string name, string v1, string v2)
    {
        var src = Path.Combine(_src, name);
        var dst = Path.Combine(_dst, name);
        File.WriteAllText(dst, v1);
        File.WriteAllText(src, v2);
        return (src, dst);
    }

    [Fact]
    public void 迁移_旧的随机哈希库被采纳_源端已改文件静默升级而非冲突副本()
    {
        Directory.CreateDirectory(Path.Combine(_home, "state"));
        var legacyDb = Path.Combine(_home, "state", "评估任务-1A2B3C4D.db");
        var (src, dst) = SeedTwoSidedFile("keep.txt", v1: "old-version", v2: "new-version-v2");
        // 旧库基线：keep.txt 记录 v1（size + 目标端 mtime——两端此前同步一致）
        using (var legacy = new SqliteStateStore(legacyDb))
            legacy.Upsert([new DataSys.Core.Model.FileEntry(
                "keep.txt", new FileInfo(dst).Length, File.GetLastWriteTimeUtc(dst), IsDir: false)]);

        RunOnce(SyncMode.ToRemote);

        Assert.False(File.Exists(legacyDb),
            "旧库文件应被移走（迁移为稳定名）。实际状态目录：" +
            string.Join(", ", Directory.GetFiles(Path.Combine(_home, "state")).Select(Path.GetFileName)));
        Assert.Equal("new-version-v2", File.ReadAllText(Path.Combine(_dst, "keep.txt")));
        Assert.Empty(Directory.GetFiles(_dst, "*.conflict-*"));
        _ = src;
    }

    [Fact]
    public void 迁移_多个旧库时采纳最新的一个()
    {
        Directory.CreateDirectory(Path.Combine(_home, "state"));
        var old = Path.Combine(_home, "state", "评估任务-11111111.db");
        var newer = Path.Combine(_home, "state", "评估任务-22222222.db");
        SeedTwoSidedFile("keep.txt", v1: "old-version", v2: "new-version-v2");
        // 旧库：基线没有 keep.txt（丢失态，采纳它会整树冲突副本）；新库：基线健康
        using (var s = new SqliteStateStore(old))
            s.Upsert([new DataSys.Core.Model.FileEntry("other.txt", 1, DateTime.UtcNow, IsDir: false)]);
        Thread.Sleep(50);
        var dstFile = Path.Combine(_dst, "keep.txt");
        using (var s = new SqliteStateStore(newer))
            s.Upsert([new DataSys.Core.Model.FileEntry(
                "keep.txt", new FileInfo(dstFile).Length, File.GetLastWriteTimeUtc(dstFile), IsDir: false)]);

        RunOnce(SyncMode.ToRemote);

        Assert.Equal("new-version-v2", File.ReadAllText(dstFile));
        Assert.Empty(Directory.GetFiles(_dst, "*.conflict-*"));   // 采纳了最新的健康库
    }

    public void Dispose()
    {
        foreach (var d in new[] { _home, _src, _dst })
            try { Directory.Delete(d, true); } catch { }
    }
}
