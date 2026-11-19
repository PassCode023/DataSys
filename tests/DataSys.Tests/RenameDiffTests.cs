using DataSys.Core.Diff;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>rename 追踪（比对器纯逻辑）：一侧路径消失 + 新路径出现且元数据吻合 → 对端执行移动而非删+拷。</summary>
public class RenameDiffTests
{
    private static readonly DateTime T0 = new(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);

    private static FileEntry F(string path, long size = 1, DateTime? mtime = null, bool isDir = false, string? hash = null)
        => new(path, size, mtime ?? T0.AddHours(size), isDir, hash);

    private static Dictionary<string, FileEntry> D(params FileEntry[] entries)
        => new(entries.Select(e => KeyValuePair.Create(e.RelPath, e)), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void 双向_本地重命名_对端执行RenameRemote()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("new.txt", 10, T0));                        // 本地：old 消失、new 出现，元数据吻合
        var remote = D(F("old.txt", 10, T0));                       // 远程：old 未动、new 不存在

        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, remote);

        var rename = Assert.Single(actions);
        Assert.Equal(ActionKind.RenameRemote, rename.Kind);
        Assert.Equal("old.txt", rename.RelPath);
        Assert.Equal("new.txt", rename.ToPath);
        Assert.Equal(10, rename.Source!.Size);
    }

    [Fact]
    public void 双向_远程重命名_对端执行RenameLocal()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("old.txt", 10, T0));
        var remote = D(F("new.txt", 10, T0));

        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, remote);

        var rename = Assert.Single(actions);
        Assert.Equal(ActionKind.RenameLocal, rename.Kind);
        Assert.Equal("new.txt", rename.ToPath);
    }

    [Fact]
    public void 双向_对端改过源文件_不配对_退回删除新增语义()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("new.txt", 10, T0));
        var remote = D(F("old.txt", 22, T0.AddHours(9)));           // 远程把 old 改过了

        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, remote);

        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.RenameLocal or ActionKind.RenameRemote);
        // 改动胜过删除：远程修改版 old 复活到本地；本地 new 复制到远程 —— 内容零丢失
        Assert.Contains(actions, a => a.Kind == ActionKind.CopyToLocal && a.RelPath == "old.txt");
        Assert.Contains(actions, a => a.Kind == ActionKind.CopyToRemote && a.RelPath == "new.txt");
    }

    [Fact]
    public void 双向_对端已存在新路径_不配对()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("new.txt", 10, T0));
        var remote = D(F("old.txt", 10, T0), F("new.txt", 33, T0.AddHours(7)));   // 远程已有自己的 new

        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, remote);

        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.RenameLocal or ActionKind.RenameRemote);
    }

    [Fact]
    public void 双向_大小或时间不吻合_不视为重命名()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("new.txt", 99, T0));                        // 大小不同 → 只是删除+新建
        var remote = D(F("old.txt", 10, T0));

        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, remote);

        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.RenameLocal or ActionKind.RenameRemote);
        Assert.Contains(actions, a => a.Kind == ActionKind.DeleteRemote && a.RelPath == "old.txt");
        Assert.Contains(actions, a => a.Kind == ActionKind.CopyToRemote && a.RelPath == "new.txt");
    }

    [Fact]
    public void 本地同步_远程重命名_本地执行RenameLocal()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("old.txt", 10, T0));                        // 目标端未动
        var remote = D(F("new.txt", 10, T0));                       // 源端重命名

        var actions = SyncDiffer.Diff(SyncMode.ToLocal, baseline, local, remote);

        var rename = Assert.Single(actions);
        Assert.Equal(ActionKind.RenameLocal, rename.Kind);
    }

    [Fact]
    public void 本地同步_本地重命名_不配对_保持目标自由语义()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("new.txt", 10, T0));                        // 目标端自作主张改名
        var remote = D(F("old.txt", 10, T0));                       // 源端未动 → 无动作（清理器会移除基线，下轮复活 old）

        var actions = SyncDiffer.Diff(SyncMode.ToLocal, baseline, local, remote);

        Assert.Empty(actions);
    }

    [Fact]
    public void 远程同步_本地重命名_远程执行RenameRemote()
    {
        var baseline = D(F("old.txt", 10, T0));
        var local = D(F("new.txt", 10, T0));
        var remote = D(F("old.txt", 10, T0));

        var actions = SyncDiffer.Diff(SyncMode.ToRemote, baseline, local, remote);

        Assert.Equal(ActionKind.RenameRemote, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 双向_子目录内文件重命名_同样配对()
    {
        var baseline = D(F("docs/old.md", 5, T0));
        var local = D(F("docs/sub/new.md", 5, T0));
        var remote = D(F("docs/old.md", 5, T0));

        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, remote);

        var rename = Assert.Single(actions);
        Assert.Equal(ActionKind.RenameRemote, rename.Kind);
        Assert.Equal("docs/sub/new.md", rename.ToPath);
    }

    // ---------- 同内容短路径：避免同内容同时间被误判冲突 ----------

    [Fact]
    public void 双向_两端同改但内容元数据一致_仅补记基线()
    {
        var baseline = D(F("a.txt", 5, T0));
        var both = D(F("a.txt", 5, T0.AddHours(3)));                // 两端改成一样的
        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, both, D(F("a.txt", 5, T0.AddHours(3))));

        var mark = Assert.Single(actions);
        Assert.Equal(ActionKind.MarkSynced, mark.Kind);
        Assert.Equal(T0.AddHours(3), mark.Source!.MtimeUtc);        // 基线记到新元数据
    }

    [Fact]
    public void 双向_两端独立新建_内容元数据完全一致_视为已同步()
    {
        var l = D(F("a.txt", 5, T0));
        var r = D(F("a.txt", 5, T0));
        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, D(), l, r);

        Assert.Equal(ActionKind.MarkSynced, Assert.Single(actions).Kind);
    }

    // ---------- v1.5.0 P0-2b：rename 配对规模化 ----------

    [Fact]
    public void 大批量重命名_近线性时间完成_配对正确()
    {
        // 旧实现 deletedPaths × createdEntries 逐一 FirstOrDefault 为 O(D×C)：
        // 10 万文件批量改名（整目录重命名）≈ 数十亿次元数据比较，通道假死（v1.5.0 评估 P0-2b）。
        // 构造最坏配对顺序：旧路径按名字升序处理时，其配对的新路径位于新建列表末尾。
        const int n = 100_000;
        var baseline = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var local = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            // 旧路径升序 z00000..z99999 对应 size 99999..0；其配对 a{size} 在新建列表（升序）中逐个靠后
            var oldPath = $"old/z{n - 1 - i:00000}.txt";
            var newPath = $"new/a{i:00000}.txt";
            baseline[oldPath] = F(oldPath, i, T0);
            local[newPath] = F(newPath, i, T0);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var actions = SyncDiffer.Diff(SyncMode.Bidirectional, baseline, local, baseline);
        sw.Stop();

        var renames = actions.Where(a => a.Kind == ActionKind.RenameRemote).ToList();
        Assert.Equal(n, renames.Count);
        // 配对按 size 一一对应（O(N) 校验，不得在断言里引入二次复杂度）
        var byOld = renames.ToDictionary(a => a.RelPath, a => a.ToPath!);
        for (var i = 0; i < n; i++)
            Assert.Equal($"new/a{i:00000}.txt", byOld[$"old/z{n - 1 - i:00000}.txt"]);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10),
            $"10 万改名应近线性完成，实际 {sw.Elapsed.TotalSeconds:F1}s");
    }
}
