using DataSys.Core;
using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;
using Exec = DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>同步通道集成：扫描 + 三方比对 + 执行 + 基线清理，真实目录与 SQLite 状态库。</summary>
public class SyncPassTests : IDisposable
{
    private readonly string _local = TempDir("local");
    private readonly string _remote = TempDir("remote");
    private readonly string _db = TempFile("state.db");
    private readonly SqliteStateStore _store;

    public SyncPassTests()
    {
        Directory.CreateDirectory(_local);
        Directory.CreateDirectory(_remote);
        _store = new SqliteStateStore(_db);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-pass-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-pass-{Guid.NewGuid():N}-{name}");

    private string L(string rel) => Path.Combine(_local, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_remote, rel.Replace('/', Path.DirectorySeparatorChar));

    private SyncPassResult Pass(SyncMode mode)
        => SyncPass.Run(mode, _local, _remote, _store, ExcludeMatcher.None);

    [Fact]
    public void 扫描阶段上报已扫描条目数_结果携带扫描总数()
    {
        File.WriteAllText(L("a.txt"), "a");
        Directory.CreateDirectory(L("sub"));
        File.WriteAllText(L("sub/b.txt"), "b");
        File.WriteAllText(R("c.txt"), "c");

        var events = new List<Exec.SyncPassProgress>();
        var result = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, _store, ExcludeMatcher.None,
            new SyncPassOptions { Progress = new InlineCollector(events) });

        // 本地 3 条目（a.txt + sub + sub/b.txt）+ 远程 1 条目（c.txt）
        Assert.Equal(4, result.ScannedEntries);
        var scanEvents = events.Where(e => e.Phase == Exec.SyncProgressPhase.Scan && e.ScannedItems >= 0).ToList();
        Assert.NotEmpty(scanEvents);
        Assert.Equal(4, scanEvents.Max(e => e.ScannedItems));   // 计数递增到扫描总数
        Assert.Contains(events, e => e.Phase == Exec.SyncProgressPhase.Diff);   // 比对阶段照常上报
    }

    /// <summary>测试内联收集器（回调同步执行，无跨线程时序问题）。</summary>
    private sealed class InlineCollector(List<Exec.SyncPassProgress> sink) : IProgress<Exec.SyncPassProgress>
    {
        public void Report(Exec.SyncPassProgress value) => sink.Add(value);
    }

    [Fact]
    public void 双向首同步_两侧异构树互相落位_第二轮无动作()
    {
        Directory.CreateDirectory(L("docs"));
        File.WriteAllText(L("docs/a.md"), "local-doc");
        Directory.CreateDirectory(R("pics"));
        File.WriteAllText(R("pics/b.png"), "remote-pic");

        var first = Pass(SyncMode.Bidirectional);

        Assert.Equal(2, first.Copied);
        Assert.Equal("local-doc", File.ReadAllText(R("docs/a.md")));
        Assert.Equal("remote-pic", File.ReadAllText(L("pics/b.png")));

        var second = Pass(SyncMode.Bidirectional);
        Assert.Equal(0, second.Copied + second.Deleted + second.Conflicts);
        Assert.Empty(second.Failures);
    }

    [Fact]
    public void 双向首同步_同名不同内容_新者胜并留冲突副本()
    {
        var newer = new DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("shared.txt"), "local-ver");
        File.SetLastWriteTimeUtc(L("shared.txt"), newer);
        File.WriteAllText(R("shared.txt"), "remote-ver");
        File.SetLastWriteTimeUtc(R("shared.txt"), newer.AddHours(-2));

        var first = Pass(SyncMode.Bidirectional);

        Assert.Equal(1, first.Conflicts);
        Assert.Equal("local-ver", File.ReadAllText(R("shared.txt")));
        Assert.Single(Directory.GetFiles(_remote, "shared.conflict-*.txt"));
        Assert.Equal(0, Pass(SyncMode.Bidirectional).Conflicts);   // 收敛
    }

    [Fact]
    public void 双向_本地删远程改_文件以远程修改版复活()
    {
        File.WriteAllText(L("f.txt"), "v1");
        File.WriteAllText(R("f.txt"), "v1");
        Pass(SyncMode.Bidirectional);

        File.Delete(L("f.txt"));
        File.WriteAllText(R("f.txt"), "v2-remote-edit");

        var pass = Pass(SyncMode.Bidirectional);

        Assert.Equal("v2-remote-edit", File.ReadAllText(L("f.txt")));   // 改动胜过删除
        var next = Pass(SyncMode.Bidirectional);
        Assert.Equal(0, next.Copied + next.Deleted);
    }

    [Fact]
    public void 本地同步_远程删除传播本地_本地自建文件保留()
    {
        File.WriteAllText(R("from-remote.txt"), "x");
        File.WriteAllText(L("mine-only.txt"), "keep-me");
        Pass(SyncMode.ToLocal);   // from-remote.txt 落到本地

        Assert.True(File.Exists(L("from-remote.txt")));

        File.Delete(R("from-remote.txt"));

        var pass = Pass(SyncMode.ToLocal);

        Assert.False(File.Exists(L("from-remote.txt")));   // 源端删除 → 目标删除
        Assert.True(File.Exists(L("mine-only.txt")));      // 目标自建 → 保留
    }

    [Fact]
    public void 远程同步_本地删除传播远程_远程自建保留()
    {
        File.WriteAllText(L("from-local.txt"), "x");
        File.WriteAllText(R("theirs-only.txt"), "keep");
        Pass(SyncMode.ToRemote);

        File.Delete(L("from-local.txt"));

        Pass(SyncMode.ToRemote);

        Assert.False(File.Exists(R("from-local.txt")));
        Assert.True(File.Exists(R("theirs-only.txt")));
    }

    [Fact]
    public void 双端都删_基线遗留条目被清理()
    {
        File.WriteAllText(L("both.txt"), "x");
        File.WriteAllText(R("both.txt"), "x");
        Pass(SyncMode.Bidirectional);
        Assert.True(_store.LoadBaseline().ContainsKey("both.txt"));

        File.Delete(L("both.txt"));
        File.Delete(R("both.txt"));

        Pass(SyncMode.Bidirectional);

        Assert.DoesNotContain("both.txt", _store.LoadBaseline().Keys);
    }

    [Fact]
    public void 本地新建空目录_同步到远程()
    {
        Directory.CreateDirectory(L("empty-dir"));

        Pass(SyncMode.Bidirectional);

        Assert.True(Directory.Exists(R("empty-dir")));
        Assert.Equal(0, Pass(SyncMode.Bidirectional).Copied);
    }

    [Fact]
    public void 本地同步_本地删掉已同步文件_下一轮从远程复活()
    {
        File.WriteAllText(R("mirror.txt"), "content");
        Pass(SyncMode.ToLocal);
        Assert.True(File.Exists(L("mirror.txt")));

        File.Delete(L("mirror.txt"));   // 目标端删除 = 本地变动，不应影响远程
        Pass(SyncMode.ToLocal);

        Assert.True(File.Exists(L("mirror.txt")));          // 镜像语义：从源端复活
        Assert.Equal("content", File.ReadAllText(L("mirror.txt")));
        Assert.True(File.Exists(R("mirror.txt")));          // 远程原封不动
    }

    [Fact]
    public void 一端根目录不可达_抛DirectoryNotFoundException供上层退避重试()
    {
        Directory.Delete(_remote, true);

        Assert.Throws<DirectoryNotFoundException>(() => Pass(SyncMode.Bidirectional));
    }
}
