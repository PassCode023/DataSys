using DataSys.Core;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;

namespace DataSys.Tests;

/// <summary>
/// v2.0.0 S3 阶段一：增量扫描。
/// 正确性判据（总纲）：同一磁盘状态下，增量产出与 TreeScanner.Scan 全量产出逐条目一致——
/// 随机操作序列（固定种子可复现）反复对照全量。回退规则：无快照/根脏/脏面过大。
/// </summary>
public class IncrementalScanTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-incr-{Guid.NewGuid():N}");
    private string Local => Path.Combine(_root, "L");

    private readonly ExcludeMatcher _filter = ExcludeMatcher.None;

    private static readonly string[] Content = ["alpha", "beta", "gamma", "delta- longer text", "ε"];

    [Fact]
    public void 随机操作序列_增量产出与全量逐条目一致()
    {
        try
        {
            Directory.CreateDirectory(Local);
            var store = new ScanSnapshotStore();
            store.PublishFull(Local, TreeScanner.Scan(Local, _filter));

            var dirs = new List<string> { "" };   // 相对目录（"" = 根）
            var files = new List<string>();       // 相对文件路径
            var rng = new Random(20261217);       // 固定种子：失败可复现

            for (var step = 0; step < 600; step++)
            {
                try
                {
                    DoRandomOp(store, dirs, files, rng, step);
                }
                catch (IOException)
                {
                    continue;   // 目录非空删不掉等：跳过这一步
                }

                // 每步都做一次增量并与全量对照；回退全量（脏面过大等）时镜像生产语义：发布快照后继续
                var dirtyBefore = store.DirtyForTest(Local);
                var incremental = store.TryScanSide(Local, _filter, CancellationToken.None, null);
                var full = TreeScanner.Scan(Local, _filter);
                if (incremental is null)
                {
                    store.PublishFull(Local, full);
                    continue;
                }
                try
                {
                    AssertSameAs(full, incremental.Entries);
                }
                catch (Xunit.Sdk.XunitException)
                {
                    throw new InvalidOperationException(
                        $"step={step} dirtyBefore=[{string.Join(",", dirtyBefore.Take(12))}] " +
                        $"rescanned={incremental.RescannedDirs}/{incremental.TotalDirs} " +
                        $"dirs=[{string.Join(",", dirs.Take(12))}] files={files.Count} " +
                        $"磁盘根=[{string.Join(",", Directory.GetFileSystemEntries(Local).Select(Path.GetFileName).Take(12))}]");
                }
            }
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    private void DoRandomOp(ScanSnapshotStore store, List<string> dirs, List<string> files, Random rng, int step)
    {
        var roll = rng.Next(100);
        switch (roll)
        {
            case < 30:   // 新建文件
            {
                var dir = dirs[rng.Next(dirs.Count)];
                var name = $"f{step}.txt";
                var rel = dir.Length == 0 ? name : $"{dir}/{name}";
                File.WriteAllText(Path.Combine(Local, rel.Replace('/', '\\')), Content[step % Content.Length] + step);
                files.Add(rel);
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, rel.Replace('/', '\\')));
                break;
            }
            case < 50 when files.Count > 0:   // 修改文件
            {
                var rel = files[rng.Next(files.Count)];
                File.WriteAllText(Path.Combine(Local, rel.Replace('/', '\\')), $"mod-{step}-" + new string('x', step % 50));
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, rel.Replace('/', '\\')));
                break;
            }
            case < 62 when files.Count > 0:   // 删除文件
            {
                var rel = files[rng.Next(files.Count)];
                File.Delete(Path.Combine(Local, rel.Replace('/', '\\')));
                files.Remove(rel);
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, rel.Replace('/', '\\')));
                break;
            }
            case < 74:   // 新建目录
            {
                var parent = dirs[rng.Next(dirs.Count)];
                var rel = parent.Length == 0 ? $"d{step}" : $"{parent}/d{step}";
                Directory.CreateDirectory(Path.Combine(Local, rel.Replace('/', '\\')));
                dirs.Add(rel);
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, rel.Replace('/', '\\')));
                break;
            }
            case < 82 when dirs.Count > 1:   // 删除空目录（从清单尾部找空的）
            {
                var rel = dirs[^1];
                Directory.Delete(Path.Combine(Local, rel.Replace('/', '\\')));   // 非空会抛 IOException → 上层跳过
                dirs.Remove(rel);
                files.RemoveAll(f => f.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase));
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, rel.Replace('/', '\\')));
                break;
            }
            case < 92 when files.Count > 0:   // 改名（同目录）
            {
                var rel = files[rng.Next(files.Count)];
                var newName = $"r{step}.txt";
                var newRel = rel[..(rel.LastIndexOf('/') + 1)] + newName;
                File.Move(Path.Combine(Local, rel.Replace('/', '\\')), Path.Combine(Local, newRel.Replace('/', '\\')));
                files.Remove(rel);
                files.Add(newRel);
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, rel.Replace('/', '\\')));   // 旧父目录（同目录标一次即可）
                break;
            }
            default:   // 周期性全量（模拟对账发布快照）
                store.PublishFull(Local, TreeScanner.Scan(Local, _filter));
                break;
        }
    }

    [Fact]
    public void 空树快照_仍是有效快照_增量正常工作()
    {
        try
        {
            Directory.CreateDirectory(Local);
            var store = new ScanSnapshotStore();
            store.PublishFull(Local, TreeScanner.Scan(Local, _filter));   // 空树：0 条目
            File.WriteAllText(Path.Combine(Local, "first.txt"), "x");
            store.MarkDirtyByFullPath(Local, Path.Combine(Local, "first.txt"));
            var result = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(result);   // 空树≠无快照：不该回退
            Assert.True(result!.Entries.ContainsKey("first.txt"));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    private static void AssertSameAs(Dictionary<string, FileEntry> full, Dictionary<string, FileEntry> incremental)
    {
        var missing = full.Keys.Except(incremental.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var extra = incremental.Keys.Except(full.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"键集不一致：增量缺 {string.Join(",", missing.Take(5))} 多 {string.Join(",", extra.Take(5))}");
        foreach (var (key, expect) in full)
        {
            var got = incremental[key];
            Assert.True(got.IsDir == expect.IsDir && got.Size == expect.Size
                        && Math.Abs((got.MtimeUtc - expect.MtimeUtc).Ticks) <= TimeSpan.FromSeconds(1).Ticks,
                $"条目 {key} 元数据不一致：全量({expect.Size},{expect.MtimeUtc:O}) 增量({got.Size},{got.MtimeUtc:O})");
        }
    }

    [Fact]
    public void 无快照_回退全量()
    {
        try
        {
            Directory.CreateDirectory(Local);
            File.WriteAllText(Path.Combine(Local, "a.txt"), "x");
            var store = new ScanSnapshotStore();
            Assert.Null(store.TryScanSide(Local, _filter, CancellationToken.None, null));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 根标脏_回退全量()
    {
        try
        {
            Directory.CreateDirectory(Local);
            File.WriteAllText(Path.Combine(Local, "a.txt"), "x");
            var store = new ScanSnapshotStore();
            store.PublishFull(Local, TreeScanner.Scan(Local, _filter));
            store.MarkAllDirty(Local);
            Assert.Null(store.TryScanSide(Local, _filter, CancellationToken.None, null));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 脏目录超过阈值_回退全量_少于阈值_正常增量()
    {
        try
        {
            Directory.CreateDirectory(Local);
            for (var i = 0; i < 220; i++)
            {
                Directory.CreateDirectory(Path.Combine(Local, $"d{i:000}"));
                File.WriteAllText(Path.Combine(Local, $"d{i:000}", "a.txt"), "x");
            }
            var store = new ScanSnapshotStore();
            store.PublishFull(Local, TreeScanner.Scan(Local, _filter));

            // 220 个脏目录 > max(200, 221/10) → 回退
            for (var i = 0; i < 220; i++)
                store.MarkDirtyByFullPath(Local, Path.Combine(Local, $"d{i:000}", "a.txt"));
            Assert.Null(store.TryScanSide(Local, _filter, CancellationToken.None, null));

            // 清回 10 个 → 正常增量
            var store2 = new ScanSnapshotStore();
            store2.PublishFull(Local, TreeScanner.Scan(Local, _filter));
            for (var i = 0; i < 10; i++)
                store2.MarkDirtyByFullPath(Local, Path.Combine(Local, $"d{i:000}", "a.txt"));
            var result = store2.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(result);
            Assert.Equal(10, result!.RescannedDirs);
            Assert.Equal(220, result.TotalDirs);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 目录消失_子树整棵移出_目录新建_子树整棵纳入()
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Local, "sub"));
            File.WriteAllText(Path.Combine(Local, "sub", "a.txt"), "old");
            File.WriteAllText(Path.Combine(Local, "top.txt"), "t");
            var store = new ScanSnapshotStore();
            store.PublishFull(Local, TreeScanner.Scan(Local, _filter));

            // 删除整个 sub 目录 → 标父目录（根）
            Directory.Delete(Path.Combine(Local, "sub"), recursive: true);
            store.MarkDirtyByFullPath(Local, Path.Combine(Local, "sub"));

            // 新建全新子树 → 标父目录（根）
            Directory.CreateDirectory(Path.Combine(Local, "new", "deep"));
            File.WriteAllText(Path.Combine(Local, "new", "deep", "n.txt"), "new");

            var result = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            Assert.NotNull(result);
            Assert.False(result!.Entries.ContainsKey("sub"));
            Assert.False(result.Entries.ContainsKey("sub/a.txt"));
            Assert.True(result.Entries.ContainsKey("new/deep/n.txt"));
            Assert.True(result.Entries.ContainsKey("top.txt"));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 排除规则_增量与全量同口径()
    {
        try
        {
            Directory.CreateDirectory(Local);
            Directory.CreateDirectory(Path.Combine(Local, "skipme"));
            File.WriteAllText(Path.Combine(Local, "skipme", "x.txt"), "x");
            File.WriteAllText(Path.Combine(Local, "keep.txt"), "k");
            var filter = new ExcludeMatcher(["skipme"]);
            var store = new ScanSnapshotStore();
            store.PublishFull(Local, TreeScanner.Scan(Local, filter));

            File.WriteAllText(Path.Combine(Local, "skipme", "y.txt"), "y");
            store.MarkDirtyByFullPath(Local, Path.Combine(Local, "skipme", "y.txt"));
            var result = store.TryScanSide(Local, filter, CancellationToken.None, null);
            Assert.NotNull(result);
            Assert.False(result!.Entries.Keys.Any(k => k.StartsWith("skipme", StringComparison.OrdinalIgnoreCase)));
            Assert.True(result.Entries.ContainsKey("keep.txt"));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    /// <summary>性能门禁（环境变量 DATASYS_PERF=1 时才跑）：2 万条目改 1 个文件，增量扫描耗时应远低于全量。</summary>
    [Fact]
    public void 性能门禁_两万条目改一个_增量远快于全量()
    {
        if (Environment.GetEnvironmentVariable("DATASYS_PERF") != "1")
            return;   // 日常全量不跑：建 2 万文件要数十秒
        try
        {
            Directory.CreateDirectory(Local);
            for (var d = 0; d < 200; d++)
            {
                var dir = Path.Combine(Local, $"d{d:000}");
                Directory.CreateDirectory(dir);
                for (var f = 0; f < 100; f++)
                    File.WriteAllText(Path.Combine(dir, $"f{f:000}.txt"), $"content-{d}-{f}");
            }
            var store = new ScanSnapshotStore();
            var full0 = TreeScanner.Scan(Local, _filter);
            store.PublishFull(Local, full0);

            var swFull = System.Diagnostics.Stopwatch.StartNew();
            var full1 = TreeScanner.Scan(Local, _filter);
            swFull.Stop();

            File.WriteAllText(Path.Combine(Local, "d010", "f050.txt"), "modified");
            store.MarkDirtyByFullPath(Local, Path.Combine(Local, "d010", "f050.txt"));

            var swIncr = System.Diagnostics.Stopwatch.StartNew();
            var result = store.TryScanSide(Local, _filter, CancellationToken.None, null);
            swIncr.Stop();

            Assert.NotNull(result);
            Assert.Equal(full1.Count, result!.Entries.Count);
            Assert.Equal(1, result.RescannedDirs);
            Assert.True(swIncr.ElapsedMilliseconds <= Math.Max(5, swFull.ElapsedMilliseconds * 0.05),
                $"增量 {swIncr.ElapsedMilliseconds}ms 应 ≤ 全量的 5%（全量 {swFull.ElapsedMilliseconds}ms）");
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }
}
