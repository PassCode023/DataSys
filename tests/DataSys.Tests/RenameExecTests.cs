using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

public class RenameExecTests : IDisposable
{
    private readonly string _l = Path.Combine(Path.GetTempPath(), $"datasync-rn-l-{Guid.NewGuid():N}");
    private readonly string _r = Path.Combine(Path.GetTempPath(), $"datasync-rn-r-{Guid.NewGuid():N}");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-rn-{Guid.NewGuid():N}.db");

    public RenameExecTests()
    {
        Directory.CreateDirectory(_l);
        Directory.CreateDirectory(_r);
    }

    private string L(string rel) => Path.Combine(_l, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_r, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        try { Directory.Delete(_l, true); } catch { }
        try { Directory.Delete(_r, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    [Fact]
    public void RenameRemote_对端文件被移动_内容与时间戳保留_基线换路径()
    {
        using var store = new SqliteStateStore(_db);
        var mtime = new DateTime(2026, 11, 10, 7, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("new.txt"), "payload");
        File.SetLastWriteTimeUtc(L("new.txt"), mtime);
        File.WriteAllText(R("old.txt"), "stale");

        var result = SyncExecutor.Execute(
            [new ActionItem(ActionKind.RenameRemote, "old.txt",
                new FileEntry("new.txt", 7, mtime, false), ToPath: "new.txt")],
            _l, _r, store);

        Assert.Equal(1, result.Renamed);
        Assert.Equal("stale", File.ReadAllText(R("new.txt")));       // 移动的是对端旧文件本身
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(R("new.txt"))); // Move 保留原时间戳
        Assert.False(File.Exists(R("old.txt")));
        var baseline = store.LoadBaseline();
        Assert.False(baseline.ContainsKey("old.txt"));
        Assert.True(baseline.ContainsKey("new.txt"));
    }

    [Fact]
    public void Rename目标路径已被占用_先删除后移动()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(R("old.txt"), "keep-me");
        File.WriteAllText(R("new.txt"), "occupied");

        SyncExecutor.Execute(
            [new ActionItem(ActionKind.RenameRemote, "old.txt",
                new FileEntry("new.txt", 7, DateTime.UtcNow, false), ToPath: "new.txt")],
            _l, _r, store);

        Assert.Equal("keep-me", File.ReadAllText(R("new.txt")));
    }

    [Fact]
    public void 双向端到端_本地改名_远程移动而非重拷_第二轮无动作()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("report.doc"), "content");
        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None);
        var firstMtime = File.GetLastWriteTimeUtc(R("report.doc"));

        File.Move(L("report.doc"), L("report-v2.doc"));      // 本地改名（时间戳不变）

        var pass = SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None);

        Assert.Equal(1, pass.Renamed);
        Assert.Equal(0, pass.Copied);
        Assert.Equal(0, pass.Deleted);
        Assert.Equal("content", File.ReadAllText(R("report-v2.doc")));
        Assert.Equal(firstMtime, File.GetLastWriteTimeUtc(R("report-v2.doc")));
        Assert.False(File.Exists(R("report.doc")));

        var second = SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None);
        Assert.Equal(0, second.Copied + second.Deleted + second.Conflicts + second.Renamed);
    }

    [Fact]
    public void 本地同步_本地擅自改名_旧文件复活_新名字保留为目标自建()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(R("origin.txt"), "from-remote");
        SyncPass.Run(SyncMode.ToLocal, _l, _r, store, ExcludeMatcher.None);   // 本地拿到 origin.txt

        File.Move(L("origin.txt"), L("renamed.txt"));         // 目标端（本地）擅自改名
        SyncPass.Run(SyncMode.ToLocal, _l, _r, store, ExcludeMatcher.None);
        SyncPass.Run(SyncMode.ToLocal, _l, _r, store, ExcludeMatcher.None);   // 复活发生在清理后的下一轮

        Assert.True(File.Exists(L("origin.txt")), "镜像语义：源端还在 → 旧名复活");
        Assert.Equal("from-remote", File.ReadAllText(L("origin.txt")));
        Assert.True(File.Exists(L("renamed.txt")), "目标自建改名文件保留");
        Assert.True(File.Exists(R("origin.txt")), "源端不受影响");
    }
}
