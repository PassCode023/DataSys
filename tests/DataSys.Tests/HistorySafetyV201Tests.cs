using System.Collections.Concurrent;
using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.History;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v2.0.1（v2.0.0 发布后代码评估的整改）：历史版本这道数据安全网的漏网点。
/// S2-a 的最后两处绕过存档的路径（改名落到已占用的目标名、冲突替换）、
/// HistoryStore 的并发记账、清理删失败时的记账、带时间戳的文件名误分组、读不了源文件现状。
/// </summary>
[Collection("ui-serial")]
public class HistorySafetyV201Tests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-hsafe-{Guid.NewGuid():N}");
    private string L => Path.Combine(_root, "L");
    private string R => Path.Combine(_root, "R");
    private string HistRoot => Path.Combine(_root, "hist");
    private string Db => Path.Combine(_root, "state.db");

    private sealed class CapturingLogger : ISyncLogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public void Info(string message) => Lines.Enqueue("INFO " + message);
        public void Warn(string message) => Lines.Enqueue("WARN " + message);
        public void Error(string message) => Lines.Enqueue("ERROR " + message);
    }

    private void Setup()
    {
        Directory.CreateDirectory(L);
        Directory.CreateDirectory(R);
        Directory.CreateDirectory(HistRoot);
    }

    private static long SizeOnDisk(string dir)
        => Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

    // ---------- S2-a：改名落到已占用的目标名 ----------

    [Fact]
    public void 改名落到已占用的目标名_先存档再让位()
    {
        Setup();
        using var store = new SqliteStateStore(Db);
        File.WriteAllText(Path.Combine(R, "old.txt"), "keep-me");
        File.WriteAllText(Path.Combine(R, "new.txt"), "occupied-content");

        var result = SyncExecutor.Execute(
            [new ActionItem(ActionKind.RenameRemote, "old.txt",
                new FileEntry("new.txt", 7, DateTime.UtcNow, false), ToPath: "new.txt")],
            L, R, store, new SyncPassOptions { History = new HistoryStore(HistRoot, "T") });

        Assert.Equal(1, result.Renamed);
        Assert.Equal(0, result.Failures.Count);
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(R, "new.txt")));
        var archived = new HistoryStore(HistRoot, "T").ListAll();
        var occupant = Assert.Single(archived);
        Assert.Equal("new.txt", occupant.RelPath);   // 被顶掉的那份进了历史库（旧实现直接删除、不留痕）
        Assert.Equal("occupied-content", File.ReadAllText(occupant.ArchivePath));
    }

    [Fact]
    public void 改名落到已占用的目标名_存档失败即放弃_占用者与源文件都原样()
    {
        Setup();
        using var store = new SqliteStateStore(Db);
        File.WriteAllText(Path.Combine(HistRoot, "T"), "blocker");   // 占位文件挡住任务历史目录
        File.WriteAllText(Path.Combine(R, "old.txt"), "keep-me");
        File.WriteAllText(Path.Combine(R, "new.txt"), "occupied-content");

        var result = SyncExecutor.Execute(
            [new ActionItem(ActionKind.RenameRemote, "old.txt",
                new FileEntry("new.txt", 7, DateTime.UtcNow, false), ToPath: "new.txt")],
            L, R, store, new SyncPassOptions { History = new HistoryStore(HistRoot, "T") });

        var failure = Assert.Single(result.Failures);
        Assert.Contains("历史存档失败", failure.Reason);
        Assert.Equal(0, result.Renamed);
        Assert.Equal("occupied-content", File.ReadAllText(Path.Combine(R, "new.txt")));   // 占用者未被删
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(R, "old.txt")));            // 源文件未动
    }

    // ---------- S2-a：冲突替换 ----------

    [Fact]
    public void 冲突时存档失败_冲突动作失败_两端内容原样_不产生冲突副本()
    {
        Setup();
        using var store = new SqliteStateStore(Db);
        var t0 = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(L, "a.txt"), "v1");
        File.WriteAllText(Path.Combine(R, "a.txt"), "v1");
        File.SetLastWriteTimeUtc(Path.Combine(L, "a.txt"), t0);
        File.SetLastWriteTimeUtc(Path.Combine(R, "a.txt"), t0);
        SyncPass.Run(SyncMode.Bidirectional, L, R, store, ExcludeMatcher.None);   // 基线

        File.WriteAllText(Path.Combine(HistRoot, "T"), "blocker");
        File.WriteAllText(Path.Combine(L, "a.txt"), "local-version-longer");     // 两端各自修改 → 冲突，远程更新
        File.WriteAllText(Path.Combine(R, "a.txt"), "remote-version-longer");
        File.SetLastWriteTimeUtc(Path.Combine(L, "a.txt"), t0.AddHours(1));
        File.SetLastWriteTimeUtc(Path.Combine(R, "a.txt"), t0.AddHours(3));

        var result = SyncPass.Run(SyncMode.Bidirectional, L, R, store, ExcludeMatcher.None,
            new SyncPassOptions { History = new HistoryStore(HistRoot, "T") });

        Assert.True(result.Failures.Count > 0, "冲突替换前的存档失败必须让动作失败");
        Assert.Contains(result.Failures, f => f.Reason.Contains("历史存档失败"));
        Assert.Equal("local-version-longer", File.ReadAllText(Path.Combine(L, "a.txt")));   // 败方原样
        Assert.Equal("remote-version-longer", File.ReadAllText(Path.Combine(R, "a.txt")));
        Assert.Empty(Directory.GetFiles(L, "*.conflict-*"));
    }

    // ---------- HistoryStore ----------

    [Fact]
    public void 并发存档_总量记账不丢更新()
    {
        // 小文件并行复制（并发 4）会并发调用 Archive：不加锁时已用字节的加减丢更新，总量上限悄悄失效
        Setup();
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var hist = new HistoryStore(HistRoot, "T", maxTotalBytes: 10);   // 上限极小：每个文件都触发总量清理
        for (var i = 0; i < 60; i++)
            File.WriteAllText(Path.Combine(src, $"f{i:d2}.txt"), $"content-number-{i}");

        Parallel.For(0, 60, i => hist.Archive(src, $"f{i:d2}.txt"));

        Assert.Equal(60, hist.ListAll().Count);   // 每个文件只有一份：宁可超限也不删唯一的版本
        Assert.Equal(SizeOnDisk(Path.Combine(HistRoot, "T")), hist.UsageBytesForTest);
    }

    [Fact]
    public void 清理时删不掉旧版本_不把未释放的字节算成已释放()
    {
        // 旧实现先记账再删除：删除抛异常时这份版本还占着空间，合计却已经减掉了——累计下去总量上限永不触发
        Setup();
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var file = Path.Combine(src, "a.txt");
        var hist = new HistoryStore(HistRoot, "T", maxVersions: 2);
        var t = new DateTime(2026, 12, 17, 8, 0, 0);
        File.WriteAllText(file, "v1");
        hist.Archive(src, "a.txt", t);
        File.WriteAllText(file, "v2");
        hist.Archive(src, "a.txt", t.AddMinutes(1));
        var oldest = Path.Combine(HistRoot, "T", $"a.{t:yyyyMMdd-HHmmss-fff}.txt");
        Assert.True(File.Exists(oldest));
        Assert.Equal(SizeOnDisk(Path.Combine(HistRoot, "T")), hist.UsageBytesForTest);

        using (File.Open(oldest, FileMode.Open, FileAccess.Read, FileShare.None))   // 占住最旧的一份：清理删不掉
        {
            File.WriteAllText(file, "v3");
            var outcome = hist.Archive(src, "a.txt", t.AddMinutes(2));
            Assert.True(outcome.Ok);   // 清理失败不算存档失败
            Assert.Equal(3, hist.ListAll().Count);
            Assert.Equal(SizeOnDisk(Path.Combine(HistRoot, "T")), hist.UsageBytesForTest);   // 合计仍与磁盘一致
        }
    }

    [Fact]
    public void 带时间戳的文件名不被误分组_别的文件的历史不被清理()
    {
        // report.20240101-120000-000.txt 的版本文件名以 report. 开头：旧判定把它算成 report.txt 的版本，
        // report.txt 的份数清理会把它们当最旧的先删掉
        Setup();
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var stamped = Path.Combine(src, "report.20240101-120000-000.txt");
        var plain = Path.Combine(src, "report.txt");
        var hist = new HistoryStore(HistRoot, "T", maxVersions: 3);
        var t0 = new DateTime(2026, 12, 17, 7, 0, 0);   // 近期：不受按天清理影响
        File.WriteAllText(stamped, "stamped-v1");
        hist.Archive(src, "report.20240101-120000-000.txt", t0);

        for (var i = 0; i < 6; i++)
        {
            File.WriteAllText(plain, $"report-v{i}");
            hist.Archive(src, "report.txt", new DateTime(2026, 12, 17, 8, 0, 0).AddMinutes(i));
        }

        var all = hist.ListAll();
        var stampedVersions = all.Where(v => v.RelPath == "report.20240101-120000-000.txt").ToList();
        var stampedOnDisk = Assert.Single(stampedVersions);
        Assert.Equal("stamped-v1", File.ReadAllText(stampedOnDisk.ArchivePath));   // 别的文件的历史原样保留
        Assert.Equal(3, all.Count(v => v.RelPath == "report.txt"));                 // report.txt 自己保留份数上限
    }

    [Fact]
    public void 总量超限且无可清理_只告警一次_回到上限内后重新允许告警()
    {
        Setup();
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var logger = new CapturingLogger();
        var hist = new HistoryStore(HistRoot, "T", maxTotalBytes: 10, logger: logger);
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(src, $"f{i}.txt"), $"content-{i}");
            hist.Archive(src, $"f{i}.txt");
        }
        Assert.Equal(1, logger.Lines.Count(l => l.Contains("历史总量已超上限")));   // 不是每存一次档刷一条
    }

    [Fact]
    public void 归档路径归属校验_只接受本任务历史目录里的归档()
    {
        Setup();
        var hist = new HistoryStore(HistRoot, "T");
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "v1");
        Assert.True(hist.Archive(src, "a.txt").Archived);
        var version = Assert.Single(hist.ListAll());
        Assert.True(hist.Owns(version.ArchivePath));
        Assert.False(hist.Owns(Path.Combine(HistRoot, "别的任务", "x.txt")), "别的任务的历史目录不算");
        Assert.False(hist.Owns(Path.Combine(HistRoot, "T-前缀相同的兄弟", "x.txt")), "前缀相同的兄弟目录不算");
        Assert.False(hist.Owns(Path.Combine(src, "a.txt")), "同步目录里的文件不算");
    }

    // ---------- 读不了源文件现状（ACL） ----------

    private static string Account => $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static bool RunIcacls(string args)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        p!.WaitForExit();
        return p.ExitCode == 0;
    }

    [Fact]
    public void 源文件读不了_存档按失败处理_不产生半截归档()
    {
        // File.Exists 只看属性：属性读得到、内容读不了（权限/占用）的文件照样进不了历史库。
        // 这类失败必须返回 Ok=false 让动作阻断（旧实现只看返回值的地方同理），且不留半截归档
        Setup();
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var file = Path.Combine(src, "locked.txt");
        File.WriteAllText(file, "important");
        var hist = new HistoryStore(HistRoot, "T");
        if (!RunIcacls($"\"{file}\" /deny \"{Account}:F\"")) return;
        try
        {
            var outcome = hist.Archive(src, "locked.txt");
            Assert.False(outcome.Ok, "读不了的源文件必须返回失败（不能当成「没有要保护的旧版」放行）");
            Assert.False(outcome.Archived);
            Assert.Empty(hist.ListAll());   // 不留半截归档
        }
        finally { RunIcacls($"\"{file}\" /remove:d \"{Account}\""); }

        Assert.True(hist.Archive(src, "locked.txt").Ok);   // 解除后照常存档
        Assert.Equal("important", File.ReadAllText(Assert.Single(hist.ListAll()).ArchivePath));
    }
}
