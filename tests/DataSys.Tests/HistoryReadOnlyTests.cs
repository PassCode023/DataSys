using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.History;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v2.0.2 整改：只读文件与历史版本库。
/// File.Copy 会继承源文件的 ReadOnly 属性，而只读文件上 SetLastWriteTimeUtc 会抛「访问被拒绝」——
/// 旧实现 Archive 在复制后直接设时间戳，导致只读文件的存档必然失败：删除/冲突/改名占位/整树让位/还原
/// 全部被「历史存档失败」永久阻断，且失败前已拷出的半成品留在历史目录里越重试越多。
/// 语义：只读不是「不能覆盖/删除」的保护（引擎本来就在覆盖/删除前 MakeWritable），
/// 历史存档必须正常完成；清理也必须能删掉遗留的只读归档。
/// </summary>
public class HistoryReadOnlyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-rohist-{Guid.NewGuid():N}");
    private string L => Path.Combine(_root, "L");
    private string R => Path.Combine(_root, "R");
    private string HistRoot => Path.Combine(_root, "hist");
    private string Db => Path.Combine(_root, "state.db");

    public HistoryReadOnlyTests()
    {
        Directory.CreateDirectory(L);
        Directory.CreateDirectory(R);
        Directory.CreateDirectory(HistRoot);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.Exists(_root)
                         ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : [])
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 清理尽力而为
        }
    }

    private static void MakeReadOnly(string path)
        => File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);

    private static void W(string path, string content, DateTime? mtimeUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (mtimeUtc is not null) File.SetLastWriteTimeUtc(path, mtimeUtc.Value);
    }

    private HistoryStore History(int maxVersions = 10) => new(HistRoot, "T", maxVersions);

    [Fact]
    public void 只读文件存档_成功且时间戳为归档时刻()
    {
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var file = Path.Combine(src, "doc.txt");
        W(file, "read-only-content");
        MakeReadOnly(file);
        var stamp = new DateTime(2026, 12, 18, 8, 0, 0);
        var hist = History();

        var outcome = hist.Archive(src, "doc.txt", stamp);

        Assert.True(outcome.Ok, $"只读文件也必须能存入历史库：{outcome.Error}");
        Assert.True(outcome.Archived);
        var version = Assert.Single(hist.ListAll());
        Assert.Equal("read-only-content", File.ReadAllText(version.ArchivePath));
        Assert.Equal(stamp.ToUniversalTime(), File.GetLastWriteTimeUtc(version.ArchivePath));
        Assert.Equal(new FileInfo(version.ArchivePath).Length, hist.UsageBytesForTest);   // 记账与磁盘一致
    }

    [Fact]
    public void 只读目标文件_删除传播时存档成功且正常删除()
    {
        var t0 = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        W(Path.Combine(L, "a.txt"), "v1", t0);
        W(Path.Combine(R, "a.txt"), "v1", t0);
        using var store = new SqliteStateStore(Db);
        SyncPass.Run(SyncMode.Bidirectional, L, R, store, ExcludeMatcher.None);   // 基线

        MakeReadOnly(Path.Combine(R, "a.txt"));   // 目标端只读（从光盘/归档拷来的目录很常见）
        File.Delete(Path.Combine(L, "a.txt"));    // 源端删除 → 传播删除到目标端
        var hist = History();
        var result = SyncPass.Run(SyncMode.Bidirectional, L, R, store, ExcludeMatcher.None,
            new SyncPassOptions { History = hist });

        Assert.Empty(result.Failures);
        Assert.False(File.Exists(Path.Combine(R, "a.txt")), "只读不能阻止语义上的删除");
        var version = Assert.Single(hist.ListAll());
        Assert.Equal("a.txt", version.RelPath);
        Assert.Equal("v1", File.ReadAllText(version.ArchivePath));
    }

    [Fact]
    public void 只读败方文件_冲突替换时存档成功且产生冲突副本()
    {
        var t0 = new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);
        W(Path.Combine(L, "a.txt"), "v1", t0);
        W(Path.Combine(R, "a.txt"), "v1", t0);
        using var store = new SqliteStateStore(Db);
        SyncPass.Run(SyncMode.Bidirectional, L, R, store, ExcludeMatcher.None);

        W(Path.Combine(L, "a.txt"), "local-newer-longer", t0.AddHours(3));
        W(Path.Combine(R, "a.txt"), "remote-older-longer", t0.AddHours(1));
        MakeReadOnly(Path.Combine(R, "a.txt"));   // 败方（远程）只读
        var hist = History();
        var result = SyncPass.Run(SyncMode.Bidirectional, L, R, store, ExcludeMatcher.None,
            new SyncPassOptions { History = hist });

        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Conflicts);
        Assert.Equal("local-newer-longer", File.ReadAllText(Path.Combine(R, "a.txt")));
        var copy = Assert.Single(Directory.GetFiles(R, "a.conflict-*.txt"));
        Assert.Equal("remote-older-longer", File.ReadAllText(copy));
        var version = Assert.Single(hist.ListAll());
        Assert.Equal("remote-older-longer", File.ReadAllText(version.ArchivePath));
    }

    [Fact]
    public void 只读占位目标_改名让位时存档成功()
    {
        W(Path.Combine(R, "old.txt"), "keep-me");
        W(Path.Combine(R, "new.txt"), "occupied-content");
        MakeReadOnly(Path.Combine(R, "new.txt"));
        using var store = new SqliteStateStore(Db);
        var hist = History();

        var result = SyncExecutor.Execute(
            [new ActionItem(ActionKind.RenameRemote, "old.txt",
                new FileEntry("new.txt", 7, DateTime.UtcNow, false), ToPath: "new.txt")],
            L, R, store, new SyncPassOptions { History = hist });

        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Renamed);
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(R, "new.txt")));
        var version = Assert.Single(hist.ListAll());
        Assert.Equal("new.txt", version.RelPath);
        Assert.Equal("occupied-content", File.ReadAllText(version.ArchivePath));
    }

    [Fact]
    public void 清理只读旧归档_仍能按份数上限删除()
    {
        // 修复前失败重试留下的只读孤儿归档：清理必须能把它们删掉，否则份数/总量上限形同虚设
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var file = Path.Combine(src, "a.txt");
        var hist = History(maxVersions: 2);
        var t = new DateTime(2026, 12, 18, 8, 0, 0);

        W(file, "v1");
        Assert.True(hist.Archive(src, "a.txt", t).Ok);
        var oldest = Assert.Single(hist.ListAll()).ArchivePath;
        MakeReadOnly(oldest);
        W(file, "v2");
        Assert.True(hist.Archive(src, "a.txt", t.AddMinutes(1)).Ok);
        W(file, "v3");
        var outcome = hist.Archive(src, "a.txt", t.AddMinutes(2));

        Assert.True(outcome.Ok);
        Assert.False(File.Exists(oldest), "只读的旧归档必须能被清理掉");
        var all = hist.ListAll();
        Assert.Equal(2, all.Count);
        Assert.Equal(["v2", "v3"], all.OrderBy(v => v.ArchivedAt).Select(v => File.ReadAllText(v.ArchivePath)).ToArray());
        Assert.Equal(new FileInfo(all[0].ArchivePath).Length + new FileInfo(all[1].ArchivePath).Length,
            hist.UsageBytesForTest);
    }
}
