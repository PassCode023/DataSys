using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.History;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>历史版本库：覆盖/删除前把旧版存入本机集中目录，按「份数 + 天数」双限清理。</summary>
public class HistoryTests : IDisposable
{
    private readonly string _l = Mk("l");
    private readonly string _r = Mk("r");
    private readonly string _hist = Mk("hist");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-hist-{Guid.NewGuid():N}.db");

    private static string Mk(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-hist-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    private HistoryStore NewStore(int maxVersions = 10, int retentionDays = 90) => new(
        _hist, "任务A", maxVersions, TimeSpan.FromDays(retentionDays));

    private string L(string rel) => Path.Combine(_l, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_r, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        try { Directory.Delete(_l, true); } catch { }
        try { Directory.Delete(_r, true); } catch { }
        try { Directory.Delete(_hist, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    [Fact]
    public void 覆盖前存版_旧内容进入历史目录_镜像相对路径加时间戳()
    {
        using var store = new SqliteStateStore(_db);
        var t = new DateTime(2026, 11, 10, 6, 0, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(R("docs"));
        Directory.CreateDirectory(L("docs"));
        File.WriteAllText(R("docs/report.txt"), "old-v1");
        File.SetLastWriteTimeUtc(R("docs/report.txt"), t);
        File.WriteAllText(L("docs/report.txt"), "new-v2-longer");

        var options = new SyncPassOptions { History = NewStore() };
        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None, options);

        var saved = Directory.GetFiles(Path.Combine(_hist, "任务A", "docs"), "report.*.txt");
        Assert.Single(saved);
        Assert.Equal("old-v1", File.ReadAllText(saved[0]));
        Assert.Matches(@"^report\.\d{8}-\d{6}-\d{3}\.txt$", Path.GetFileName(saved[0]));
    }

    [Fact]
    public void 删除前存版_被删文件旧版保留()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("gone.txt"), "about-to-die");
        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None,
            new SyncPassOptions { History = NewStore() });

        File.Delete(L("gone.txt"));   // 本地删 → 双向传播删远程；删前存版
        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None,
            new SyncPassOptions { History = NewStore() });

        Assert.False(File.Exists(R("gone.txt")));
        var saved = Directory.GetFiles(Path.Combine(_hist, "任务A"), "gone.*.txt");
        Assert.Single(saved);
        Assert.Equal("about-to-die", File.ReadAllText(saved[0]));
    }

    [Fact]
    public void 历史库null时_行为与从前一致不存版()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(R("a.txt"), "old");
        File.WriteAllText(L("a.txt"), "new-content");

        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None);   // 无 History

        Assert.Equal("new-content", File.ReadAllText(R("a.txt")));
        Assert.Empty(Directory.GetFiles(_hist, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void 冲突副本与历史互补_冲突时败方进历史且留冲突副本()
    {
        using var store = new SqliteStateStore(_db);
        var tNew = new DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("x.txt"), "local-new");
        File.SetLastWriteTimeUtc(L("x.txt"), tNew);
        File.WriteAllText(R("x.txt"), "remote-old");
        File.SetLastWriteTimeUtc(R("x.txt"), tNew.AddHours(-2));

        SyncPass.Run(SyncMode.Bidirectional, _l, _r, store, ExcludeMatcher.None,
            new SyncPassOptions { History = NewStore() });

        // 冲突副本在对端目录（对端可见，便于人工对照）
        Assert.Single(Directory.GetFiles(_r, "x.conflict-*.txt"));
        // 历史库也留了一份旧版
        var saved = Directory.GetFiles(Path.Combine(_hist, "任务A"), "x.*.txt");
        Assert.Single(saved);
        Assert.Equal("remote-old", File.ReadAllText(saved[0]));
    }

    [Fact]
    public void 超出份数上限_最旧的被清理()
    {
        var hist = NewStore(maxVersions: 3);

        for (var i = 1; i <= 5; i++)
        {
            // 模拟 5 次历史存档（文件名时间戳递增保证排序）
            hist.Archive(_r, "v.txt", stampOverride: new DateTime(2026, 11, 10, 0, i, 0));
            File.WriteAllText(R("v.txt"), $"v{i + 1}");   // 内容变化，下一轮再存
        }

        var files = Directory.GetFiles(Path.Combine(_hist, "任务A"), "v.*.txt");
        Assert.Equal(3, files.Length);
        // 保留的是最新的 3 份（v3/v4/v5 对应的存档）
        Assert.DoesNotContain(files, f => File.ReadAllText(f) == "v1");
        Assert.Contains(files, f => File.ReadAllText(f) == "v5");
    }

    [Fact]
    public void 超过保留天数_过期版本被清理()
    {
        var hist = NewStore(retentionDays: 7);
        File.WriteAllText(R("old.txt"), "keep");
        var oldStamp = new DateTime(2026, 11, 2, 0, 0, 0);   // 距今 8 天以上
        hist.Archive(_r, "old.txt", stampOverride: oldStamp);
        hist.Archive(_r, "old.txt");               // 新存档

        var files = Directory.GetFiles(Path.Combine(_hist, "任务A"), "old.*.txt");
        Assert.Single(files);   // 过期那份被清掉
    }

    [Fact]
    public void 历史存档失败不阻塞同步主流程()
    {
        var hist = NewStore();
        // 源文件不存在：存档应静默跳过而非抛异常
        hist.Archive(R("no-such.txt"), "no-such.txt");

        Assert.Empty(Directory.GetFiles(_hist, "*", SearchOption.AllDirectories));
    }
}
