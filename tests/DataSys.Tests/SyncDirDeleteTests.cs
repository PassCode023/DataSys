using DataSys.Core;
using DataSys.Core.History;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v1.8.1（P0）：目录级删除传播不得带走「非同步集」内容。旧实现 Delete 对目录直接
/// Directory.Delete(recursive)——源端删除整个文件夹时，目标端文件夹里的目标自建文件
/// （违背「自建文件永久保留」）、冲突副本（*.conflict-* 被默认排除规则挡在扫描外，
/// 不会被拷走）、排除文件全部被连带删除且不进历史库。评估探针在 ToLocal/ToRemote/
/// 双向三个方向实跑复现。新语义：目录只删基线已知的子项（逐个存历史），删完仍有
/// 剩余内容则整个文件夹保留并在日志写明。
/// </summary>
public class SyncDirDeleteTests : IDisposable
{
    private readonly string _local = TempDir("local");
    private readonly string _remote = TempDir("remote");
    private readonly string _db = TempFile("state.db");
    private readonly string _histDir = TempDir("history");

    public SyncDirDeleteTests()
    {
        Directory.CreateDirectory(_local);
        Directory.CreateDirectory(_remote);
    }

    public void Dispose()
    {
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { Directory.Delete(_histDir, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-dirdelete-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-dirdelete-{Guid.NewGuid():N}-{name}");

    private string L(string rel) => Path.Combine(_local, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_remote, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>写入文件并自动创建父目录（File.WriteAllText 不建父目录）。</summary>
    private static void W(string path, string content, DateTime? mtimeUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (mtimeUtc is not null) File.SetLastWriteTimeUtc(path, mtimeUtc.Value);
    }

    private HistoryStore History() => new(_histDir, "t", 10, TimeSpan.FromDays(90));
    private int HistoryCount()
        => Directory.Exists(_histDir) ? Directory.GetFiles(_histDir, "*", SearchOption.AllDirectories).Length : 0;

    [Fact]
    public void 单向ToLocal_源端删除整个文件夹_目标自建文件与文件夹保留()
    {
        W(R("proj/old.txt"), "old synced");
        using var store = new SqliteStateStore(_db);
        SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);

        Directory.Delete(R("proj"), true);                                  // 源端（权威）删除整个文件夹
        Directory.CreateDirectory(L("proj"));
        File.WriteAllText(L("proj/mine.txt"), "target self-created");

        var pass2 = SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);

        Assert.True(File.Exists(L("proj/mine.txt")), "目标自建文件必须保留");
        Assert.True(Directory.Exists(L("proj")), "还有自建内容时文件夹必须保留");
        Assert.False(File.Exists(L("proj/old.txt")), "已同步内容应随源端删除");
        Assert.Contains(pass2.LogEntries, l => l.Contains("proj"));
        // 保留文件夹后，下一轮必须零动作（不反复重试、不把保留内容当新建传播）
        var pass3 = SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);
        Assert.Equal(0, pass3.Copied + pass3.Deleted + pass3.Renamed + pass3.Conflicts);
    }

    [Fact]
    public void 单向ToLocal_源端删除整个文件夹_子目录里的目标自建内容保留且无失败()
    {
        // v2.0.2：目标自建内容在嵌套子目录里时，旧实现 DeleteDirectoryKnownChildren 对非空子目录
        // 调非递归 Directory.Delete 抛异常，整个父目录删除动作失败一次并退避重跑（最终能收敛但界面报假失败）
        W(R("proj/sub/old.txt"), "old synced");
        using var store = new SqliteStateStore(_db);
        SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);

        Directory.Delete(R("proj"), true);                       // 源端（权威）删除整个文件夹
        W(L("proj/sub/mine.txt"), "target self-created in nested dir");

        var pass2 = SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);

        Assert.Empty(pass2.Failures);
        Assert.False(File.Exists(L("proj/sub/old.txt")), "已同步内容应随源端删除");
        Assert.True(File.Exists(L("proj/sub/mine.txt")), "嵌套子目录里的目标自建内容必须保留");
        Assert.True(Directory.Exists(L("proj/sub")), "还有非同步内容时子目录与父目录都保留");
        var pass3 = SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);
        Assert.Equal(0, pass3.Copied + pass3.Deleted + pass3.Renamed + pass3.Conflicts);
        Assert.Empty(pass3.Failures);
    }

    [Fact]
    public void 单向ToRemote_源端删除整个文件夹_目标自建文件与文件夹保留()
    {
        W(L("proj/old.txt"), "old synced");
        using var store = new SqliteStateStore(_db);
        SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None);

        Directory.Delete(L("proj"), true);                                  // 源端（本地权威）删除整个文件夹
        Directory.CreateDirectory(R("proj"));
        File.WriteAllText(R("proj/mine.txt"), "remote-only");

        var pass2 = SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None);

        Assert.True(File.Exists(R("proj/mine.txt")), "目标端自建文件必须保留");
        Assert.True(Directory.Exists(R("proj")), "还有自建内容时文件夹必须保留");
        Assert.False(File.Exists(R("proj/old.txt")), "已同步内容应随源端删除");
        var pass3 = SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None);
        Assert.Equal(0, pass3.Copied + pass3.Deleted + pass3.Renamed + pass3.Conflicts);
    }

    [Fact]
    public void 双向_对端删除文件夹_败方侧冲突副本保留()
    {
        var t = DateTime.UtcNow;
        W(L("doc/x.txt"), "local-older", t.AddHours(-1));
        W(R("doc/x.txt"), "remote-newer", t);

        using var store = new SqliteStateStore(_db);
        SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);
        var copies = Directory.GetFiles(L("doc"), "*.conflict-*");
        Assert.Equal(1, copies.Length);   // 前置：本地为败方，持有冲突副本

        Directory.Delete(R("doc"), true);   // 远端（胜方侧）删除整个文件夹
        var pass2 = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);

        Assert.True(File.Exists(copies[0]), "冲突副本必须保留（它是用户唯一剩下的旧版，历史关闭时无法找回）");
        Assert.True(Directory.Exists(L("doc")), "还有冲突副本时文件夹必须保留");
        Assert.False(File.Exists(L("doc/x.txt")), "已同步内容应随对端删除");
        Assert.Contains(pass2.LogEntries, l => l.Contains("保留"));
    }

    [Fact]
    public void 单向_源端删除整个文件夹_仅含已同步内容_整夹删除且子文件进历史()
    {
        W(R("proj/a.txt"), "a");
        W(R("proj/sub/b.txt"), "b");
        using var store = new SqliteStateStore(_db);
        var history = History();
        SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None,
            new SyncPassOptions { History = history });
        Assert.Equal(0, HistoryCount());

        Directory.Delete(R("proj"), true);   // 源端删除：里面只有已同步内容
        var pass2 = SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None,
            new SyncPassOptions { History = history });

        Assert.False(Directory.Exists(L("proj")), "只含已同步内容的文件夹照常删除");
        Assert.True(pass2.Deleted >= 1);
        Assert.True(HistoryCount() >= 2, "删除的文件子项必须逐个进历史库（旧实现整树删除零存档）");
        var archived = Directory.GetFiles(_histDir, "*", SearchOption.AllDirectories);
        Assert.Contains(archived, f => Path.GetFileName(f).StartsWith("a."));
        Assert.Contains(archived, f => Path.GetFileName(f).StartsWith("b."));
    }

    [Fact]
    public void 单向_目标把同步过的文件换成同名文件夹_源端删除文件_文件夹保留()
    {
        W(L("data"), "same");
        W(R("data"), "same");
        using var store = new SqliteStateStore(_db);
        SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);

        File.Delete(L("data"));
        Directory.CreateDirectory(L("data"));
        File.WriteAllText(L("data/new.txt"), "user content inside");   // 本地把文件换成同名文件夹
        File.Delete(R("data"));                                        // 源端随后删除该文件

        SyncPass.Run(SyncMode.ToLocal, _local, _remote, store, ExcludeMatcher.None);

        Assert.True(File.Exists(L("data/new.txt")), "同名文件夹里的用户内容必须保留");
        Assert.True(Directory.Exists(L("data")));
    }

    [Fact]
    public void 双向_删除文件夹_无自建内容_行为不变()
    {
        Directory.CreateDirectory(L("项目A"));
        File.WriteAllText(L("项目A/方案.txt"), "content");
        using var store = new SqliteStateStore(_db);
        SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);
        Assert.True(File.Exists(R("项目A/方案.txt")));

        Directory.Delete(L("项目A"), true);
        SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);

        Assert.False(Directory.Exists(R("项目A")), "只含已同步内容的文件夹必须照常传播删除");
    }

    [Fact]
    public void 类型冲突_源文件被占用_目标目录原样保留且零存档()
    {
        // P3（v1.8.1）：旧实现先整树存档+删除目标同名目录、之后才打开源文件——源被占用时
        // 目标目录已被删掉（内容只剩存档），下一轮重试期间目标一直缺内容。新顺序：先复制
        // 成功、落位前一刻才让位删除——源打不开时目标原样保留、零存档。
        File.WriteAllText(L("data"), "local-file");
        Directory.CreateDirectory(R("data/sub"));
        File.WriteAllText(R("data/sub/c.txt"), "remote-dir-content");
        using var store = new SqliteStateStore(_db);
        var history = History();

        using (new FileStream(L("data"), FileMode.Open, FileAccess.Read, FileShare.None))   // 锁死源文件
        {
            var pass = SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None,
                new SyncPassOptions { History = history });

            Assert.Equal(1, pass.Failures.Count);
            Assert.True(File.Exists(R("data/sub/c.txt")), "源文件占用时目标目录必须原样保留");
            Assert.Equal(0, HistoryCount());   // 复制未成功前不得白存历史归档
        }

        var pass2 = SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None,
            new SyncPassOptions { History = history });
        Assert.Equal("local-file", File.ReadAllText(R("data")));   // 解锁后正常顶替落位
        Assert.Equal(1, HistoryCount());   // 让位删除时 c.txt 进历史
    }
}
