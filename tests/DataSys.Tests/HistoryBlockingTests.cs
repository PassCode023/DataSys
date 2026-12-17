using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.History;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>v2.0.0 S2-a：任务开启历史时，存档失败必须阻断动作并按失败重试——
/// 旧实现只写一条日志继续覆盖/删除，安全网失效时旧版本无声丢失、界面毫无提示。
/// 历史关闭时行为不变。阻断手段：在历史目录位置放一个同名**文件**，归档的建目录必炸。</summary>
[Collection("ui-serial")]
public class HistoryBlockingTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-hblock-{Guid.NewGuid():N}");
    private string Local => Path.Combine(_root, "L");
    private string Remote => Path.Combine(_root, "R");
    private string HistRoot => Path.Combine(_root, "hist");
    private string DbPath => Path.Combine(_root, "state.db");
    private const string TaskName = "阻断任务";

    private string BlockerPath => Path.Combine(HistRoot, HistoryStore.HistoryDirName(TaskName));

    private void Setup(string content, DateTime mtime)
    {
        Directory.CreateDirectory(Local);
        Directory.CreateDirectory(Remote);
        Directory.CreateDirectory(HistRoot);
        File.WriteAllText(BlockerPath, "blocker");   // 文件占据历史任务目录的位置 → CreateDirectory 必失败
        File.WriteAllText(Path.Combine(Local, "a.txt"), content);
        File.WriteAllText(Path.Combine(Remote, "a.txt"), content);
        File.SetLastWriteTimeUtc(Path.Combine(Local, "a.txt"), mtime);
        File.SetLastWriteTimeUtc(Path.Combine(Remote, "a.txt"), mtime);
    }

    private HistoryStore BlockedHistory() => new(HistRoot, TaskName);

    [Fact]
    public void 覆盖时存档失败_动作失败_目标旧版原样保留_原因可见()
    {
        var store = new SqliteStateStore(DbPath);
        try
        {
            var t0 = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            Setup("v1", t0);
            // 首轮不挂历史：建立基线
            SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None);

            // 本地改为更长内容（越出 2 秒容差）→ 双向判「本地新」→ 复制覆盖远程（覆盖前须存档远程旧版）
            File.WriteAllText(Path.Combine(Local, "a.txt"), "v2-longer");
            File.SetLastWriteTimeUtc(Path.Combine(Local, "a.txt"), t0.AddHours(3));

            var result = SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None,
                new SyncPassOptions { History = BlockedHistory() });

            Assert.True(result.Failures.Count > 0, "存档失败必须让覆盖动作失败");
            Assert.Contains(result.Failures, f => f.Reason.Contains("历史存档失败"));
            Assert.Equal("v1", File.ReadAllText(Path.Combine(Remote, "a.txt")));   // 远程旧版未被覆盖
            Assert.Equal(0, result.Copied);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 删除时存档失败_动作失败_文件原样保留()
    {
        var store = new SqliteStateStore(DbPath);
        try
        {
            var t0 = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            Setup("v1", t0);
            SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None);

            File.Delete(Path.Combine(Local, "a.txt"));   // 本地删除 → 双向把删除传到远程（删除前须存档）
            var result = SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None,
                new SyncPassOptions { History = BlockedHistory() });

            Assert.True(result.Failures.Count > 0, "存档失败必须让删除动作失败");
            Assert.Contains(result.Failures, f => f.Reason.Contains("历史存档失败"));
            Assert.True(File.Exists(Path.Combine(Remote, "a.txt")), "远程文件未被删除");
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 类型顶替时整树存档失败_让位失败_目标目录原样保留()
    {
        var store = new SqliteStateStore(DbPath);
        try
        {
            var t0 = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            Directory.CreateDirectory(Local);
            Directory.CreateDirectory(Remote);
            Directory.CreateDirectory(HistRoot);
            File.WriteAllText(BlockerPath, "blocker");
            Directory.CreateDirectory(Path.Combine(Local, "d"));
            Directory.CreateDirectory(Path.Combine(Remote, "d"));
            File.WriteAllText(Path.Combine(Local, "d", "a.txt"), "x");
            File.WriteAllText(Path.Combine(Remote, "d", "a.txt"), "x");
            File.SetLastWriteTimeUtc(Path.Combine(Local, "d", "a.txt"), t0);
            File.SetLastWriteTimeUtc(Path.Combine(Remote, "d", "a.txt"), t0);
            SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None);   // 基线

            // 本地目录 d 变成同名文件 → 类型冲突：远程目录让位（让位前整树存档须成功）
            Directory.Delete(Path.Combine(Local, "d"), recursive: true);
            File.WriteAllText(Path.Combine(Local, "d"), "now-a-file");
            File.SetLastWriteTimeUtc(Path.Combine(Local, "d"), t0.AddHours(3));

            var result = SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None,
                new SyncPassOptions { History = BlockedHistory() });

            Assert.True(result.Failures.Count > 0, "整树存档失败必须让让位动作失败");
            Assert.True(Directory.Exists(Path.Combine(Remote, "d")), "远程目录未被删除");
            Assert.True(File.Exists(Path.Combine(Remote, "d", "a.txt")), "目录内容原样保留");
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 历史关闭_同样的阻断不构成故障_照常同步()
    {
        var store = new SqliteStateStore(DbPath);
        try
        {
            var t0 = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            Setup("v1", t0);
            SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None);
            File.WriteAllText(Path.Combine(Local, "a.txt"), "v2-longer");
            File.SetLastWriteTimeUtc(Path.Combine(Local, "a.txt"), t0.AddHours(3));

            var result = SyncPass.Run(SyncMode.Bidirectional, Local, Remote, store, ExcludeMatcher.None,
                new SyncPassOptions());   // 不挂历史库

            Assert.Equal(0, result.Failures.Count);
            Assert.Equal("v2-longer", File.ReadAllText(Path.Combine(Remote, "a.txt")));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }
}
