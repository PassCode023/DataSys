using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>v2.0.0 S3 阶段二：增量比对。同一磁盘状态与同一基线下，增量通道（只裁决重扫范围）
/// 的动作产出、基线结果与全量通道完全一致；范围查询与目录索引正确。</summary>
[Collection("ui-serial")]
public class IncrementalDiffTests
{
    private string NewRoot(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-incrdiff-{tag}-{Guid.NewGuid():N}");

    /// <summary>跑一轮通道；snapshots 非 null 时挂增量（forceFull 决定全量/事件语义）。</summary>
    private static SyncPassResult RunPass(SyncMode mode, string local, string remote, IStateStore store,
        ScanSnapshotStore? snapshots, bool forceFull, out string? scanNote)
    {
        var result = SyncPass.Run(mode, local, remote, store, ExcludeMatcher.None,
            new SyncPassOptions { Incremental = snapshots, ForceFullScan = forceFull });
        scanNote = result.ScanNote;
        return result;
    }

    [Fact]
    public void 增量通道与全量通道_动作与基线完全一致()
    {
        var rootA = NewRoot("a");
        var rootB = NewRoot("b");
        try
        {
            foreach (var root in new[] { rootA, rootB })
            {
                Directory.CreateDirectory(Path.Combine(root, "L", "docs"));
                Directory.CreateDirectory(Path.Combine(root, "R", "docs"));
                File.WriteAllText(Path.Combine(root, "L", "docs", "a.txt"), "v1-longer-content");
                File.WriteAllText(Path.Combine(root, "R", "docs", "a.txt"), "v1-longer-content");
                File.WriteAllText(Path.Combine(root, "L", "top.txt"), "t1");
                File.WriteAllText(Path.Combine(root, "R", "top.txt"), "t1");
            }

            // 两套完全相同的沙盒：A 走「全量首扫 → 变更 → 全量」，B 走「全量首扫 → 变更 → 增量」
            var storeA = new CachedStateStore(new SqliteStateStore(Path.Combine(rootA, "state.db")));
            var storeB = new CachedStateStore(new SqliteStateStore(Path.Combine(rootB, "state.db")));
            var snapshotsB = new ScanSnapshotStore();
            try
            {
                RunPass(SyncMode.Bidirectional, Path.Combine(rootA, "L"), Path.Combine(rootA, "R"), storeA, null, true, out _);
                RunPass(SyncMode.Bidirectional, Path.Combine(rootB, "L"), Path.Combine(rootB, "R"), storeB, snapshotsB, true, out _);

                // 相同的变更：本地改一个已有文件 + 新建一个文件 + 删除一个文件（都在子目录里）
                foreach (var root in new[] { rootA, rootB })
                {
                    File.WriteAllText(Path.Combine(root, "L", "docs", "a.txt"), "v2-much-longer-content");
                    File.WriteAllText(Path.Combine(root, "L", "docs", "new.txt"), "brand new");
                    File.Delete(Path.Combine(root, "L", "top.txt"));
                }

                var rFull = RunPass(SyncMode.Bidirectional, Path.Combine(rootA, "L"), Path.Combine(rootA, "R"), storeA, null, true, out var noteFull);
                // 增量通道：只标脏被改的父目录（与 runner 的 OnFsEvent 同口径）
                var localB = Path.Combine(rootB, "L");
                snapshotsB.MarkDirtyByFullPath(localB, Path.Combine(localB, "docs", "a.txt"));
                snapshotsB.MarkDirtyByFullPath(localB, Path.Combine(localB, "docs", "new.txt"));
                snapshotsB.MarkDirtyByFullPath(localB, Path.Combine(localB, "top.txt"));
                var rInc = RunPass(SyncMode.Bidirectional, Path.Combine(rootB, "L"), Path.Combine(rootB, "R"), storeB, snapshotsB, false, out var noteInc);

                Assert.Null(noteFull);
                Assert.NotNull(noteInc);
                Assert.Contains("增量", noteInc);

                Assert.Equal(rFull.Copied, rInc.Copied);
                Assert.Equal(rFull.Deleted, rInc.Deleted);
                Assert.Equal(rFull.Conflicts, rInc.Conflicts);
                Assert.Equal(0, rInc.Failures.Count);

                // 基线一致（字典逐条目）
                var baseA = storeA.LoadBaseline();
                var baseB = storeB.LoadBaseline();
                Assert.Equal(baseA.Count, baseB.Count);
                foreach (var (path, entry) in baseA)
                {
                    Assert.True(baseB.TryGetValue(path, out var b), $"基线缺 {path}");
                    Assert.Equal(entry.Size, b.Size);
                    Assert.Equal(entry.IsDir, b.IsDir);
                }

                // 远端结果一致
                Assert.Equal(File.ReadAllText(Path.Combine(rootA, "R", "docs", "a.txt")),
                             File.ReadAllText(Path.Combine(rootB, "R", "docs", "a.txt")));
                Assert.True(File.Exists(Path.Combine(rootA, "R", "docs", "new.txt")));
                Assert.False(File.Exists(Path.Combine(rootA, "R", "top.txt")));
                Assert.False(File.Exists(Path.Combine(rootB, "R", "top.txt")));
            }
            finally { storeA.Dispose(); storeB.Dispose(); }
        }
        finally
        {
            try { Directory.Delete(rootA, recursive: true); } catch { }
            try { Directory.Delete(rootB, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 范围查询_目录索引与全量遍历同口径()
    {
        var root = NewRoot("idx");
        try
        {
            var inner = new CachedStateStore(new SqliteStateStore(Path.Combine(root, "state.db")));
            try
            {
                inner.Upsert(
                [
                    new FileEntry("docs/a.txt", 1, DateTime.UtcNow, false),
                    new FileEntry("docs/sub/b.txt", 1, DateTime.UtcNow, false),
                    new FileEntry("docs/sub", 0, DateTime.UtcNow, true),
                    new FileEntry("top.txt", 1, DateTime.UtcNow, false),
                    new FileEntry("other/c.txt", 1, DateTime.UtcNow, false),
                ]);

                var underDocs = inner.GetBaselinePathsUnder(["docs"]);
                Assert.Equal(["docs/a.txt", "docs/sub", "docs/sub/b.txt"],
                    underDocs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray());

                var underTop = inner.GetBaselinePathsUnder([""]);   // 根 = 全部
                Assert.Equal(5, underTop.Count);

                var underNone = inner.GetBaselinePathsUnder(["不存在的目录"]);
                Assert.Empty(underNone);

                // Upsert/Remove 之后索引同帧更新
                inner.Remove(["docs/sub/b.txt"]);
                inner.Upsert([new FileEntry("docs/a2.txt", 1, DateTime.UtcNow, false)]);
                var again = inner.GetBaselinePathsUnder(["docs"]);
                Assert.DoesNotContain("docs/sub/b.txt", again);
                Assert.Contains("docs/a2.txt", again);
                Assert.Contains("docs/sub", again);   // 目录条目还在（未删除）
            }
            finally { inner.Dispose(); }
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void 对账下限_增量开启且监听有效时放宽到900秒()
    {
        Assert.Equal(300, SyncTaskRunner.EffectivePollIntervalSec(true, 5));                          // 默认（未开增量）
        Assert.Equal(900, SyncTaskRunner.EffectivePollIntervalSec(true, 5, incrementalSync: true));
        Assert.Equal(900, SyncTaskRunner.EffectivePollIntervalSec(true, 30, incrementalSync: true));
        Assert.Equal(1200, SyncTaskRunner.EffectivePollIntervalSec(true, 1200, incrementalSync: true));   // 配置更大取更大
        Assert.Equal(5, SyncTaskRunner.EffectivePollIntervalSec(false, 5, incrementalSync: true));   // 监听无效：配置值
    }
}
