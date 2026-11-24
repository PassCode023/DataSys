using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v1.7.0 P3：小文件并行复制。网络盘上小文件逐个串行复制时，耗时由逐文件往返延迟主导
/// （每文件一个 RTT）；把小文件复制并发化（默认并发度 4，仅 ≤4MB 的文件参与）后墙钟≈N/并发度×RTT。
/// 前置：BandwidthPacer 与基线批量提交器必须线程安全；日志/动作记录按原动作顺序合并，语义与串行一致。
/// 使用静态测试接缝（ParallelCopyDegreeOverride/BeforeParallelCopyDelay）——归入 ui-serial
/// 防止与其他套件并行互踩静态状态。
/// </summary>
[Collection("ui-serial")]
public class ParallelCopyV17Tests : IDisposable
{
    private readonly string _l = Mk("l");
    private readonly string _r = Mk("r");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-pcopy-{Guid.NewGuid():N}.db");

    private static string Mk(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-pcopy-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(_l, true); } catch { }
        try { Directory.Delete(_r, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    // ---------- 前置：限速器线程安全 ----------

    [Fact]
    public void 限速器_并发授予_总量配额不被丢失更新加速()
    {
        // 200KB/s 配额、共发 400KB → 串行/正确实现 ≈2s；丢失更新会让配额虚高、明显提前完成
        var pacer = new BandwidthPacer(200_000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            for (var i = 0; i < 10; i++)
                pacer.WaitPermitted(5_000);   // 每线程共 50KB，合计 400KB
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        sw.Stop();

        Assert.True(sw.Elapsed.TotalSeconds >= 1.8,
            $"并发下配额被丢失更新加速：400KB@200KB/s 应 ≥1.8s，实际 {sw.Elapsed.TotalSeconds:F2}s");
        Assert.True(sw.Elapsed.TotalSeconds <= 8, $"配额计算异常偏慢：{sw.Elapsed.TotalSeconds:F2}s");
    }

    // ---------- 并行执行：正确性 ----------

    private static SyncPassOptions Opts(List<SyncPassProgress> sink) => new()
    {
        Progress = new Collector(sink),
    };

    private sealed class Collector(List<SyncPassProgress> sink) : IProgress<SyncPassProgress>
    {
        public void Report(SyncPassProgress value)
        {
            lock (sink) sink.Add(value);
        }
    }

    [Fact]
    public void 并行复制_全部落位_基线完整_日志按动作顺序()
    {
        var actions = new List<ActionItem>();
        var contents = new Dictionary<string, string>();
        Directory.CreateDirectory(Path.Combine(_l, "d1"));
        actions.Add(new ActionItem(ActionKind.CopyToRemote, "d1", new FileEntry("d1", 0, DateTime.UtcNow, true)));
        for (var i = 0; i < 24; i++)
        {
            var rel = $"d1/f{i:D2}.txt";
            contents[rel] = $"content-{i}";
            var full = Path.Combine(_l, rel);
            File.WriteAllText(full, contents[rel]);
            File.SetLastWriteTimeUtc(full, new DateTime(2026, 1, 1).AddMinutes(i));   // 真实文件带可断言的 mtime
            actions.Add(new ActionItem(ActionKind.CopyToRemote, rel,
                new FileEntry(rel, contents[rel].Length, new DateTime(2026, 1, 1).AddMinutes(i), false)));
        }

        SyncExecutor.ParallelCopyDegreeOverride = 4;
        try
        {
            using var store = new SqliteStateStore(_db);
            var result = SyncExecutor.Execute(actions, _l, _r, store, Opts([]));

            Assert.Equal(24, result.Copied);
            Assert.Empty(result.Failures);
            for (var i = 0; i < 24; i++)
            {
                var rel = $"d1/f{i:D2}.txt";
                var dst = Path.Combine(_r, rel.Replace('/', '\\'));
                Assert.True(File.Exists(dst), $"{rel} 应落位");
                Assert.Equal($"content-{i}", File.ReadAllText(dst));
                Assert.Equal(new DateTime(2026, 1, 1).AddMinutes(i), File.GetLastWriteTimeUtc(dst));   // 保留源时间戳
            }
            // 基线完整：目录 + 24 个文件全部记账
            var baseline = store.LoadBaseline();
            Assert.Equal(25, baseline.Count);
            Assert.True(baseline.ContainsKey("d1"));
            // 日志按原动作顺序：d1 目录行在最前，文件行按编号递增
            Assert.Contains("目录 本地→远程 d1", result.LogEntries[0]);
            for (var i = 0; i < 24; i++)
                Assert.Contains($"f{i:D2}.txt", result.LogEntries[i + 1]);
            Assert.Equal(24, result.Actions.Count);
        }
        finally
        {
            SyncExecutor.ParallelCopyDegreeOverride = null;
        }
    }

    [Fact]
    public void 并行复制_墙钟随并发度缩短()
    {
        for (var i = 0; i < 12; i++)
            File.WriteAllText(Path.Combine(_l, $"f{i:D2}.txt"), $"c{i}");
        var actions = Enumerable.Range(0, 12).Select(i => new ActionItem(
            ActionKind.CopyToRemote, $"f{i:D2}.txt",
            new FileEntry($"f{i:D2}.txt", 2, DateTime.UtcNow, false))).ToList();

        SyncExecutor.ParallelCopyDegreeOverride = 4;
        SyncExecutor.BeforeParallelCopyDelay = () => Thread.Sleep(120);   // 模拟每文件网络往返
        try
        {
            using var store = new SqliteStateStore(_db);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = SyncExecutor.Execute(actions, _l, _r, store, Opts([]));
            sw.Stop();

            Assert.Equal(12, result.Copied);
            Assert.Empty(result.Failures);
            // 串行 = 12×120=1440ms；并发 4 ≈ 3×120=360ms。上限取 1000ms（余量防负载抖动）
            Assert.True(sw.ElapsedMilliseconds < 1000,
                $"并行度 4 未生效：12×120ms 应 ≈360ms（<1000ms），实际 {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            SyncExecutor.ParallelCopyDegreeOverride = null;
            SyncExecutor.BeforeParallelCopyDelay = null;
        }
    }

    [Fact]
    public void 阈值分流_只有小文件走并行_大文件保持串行()
    {
        // 1 个 5MB（> 4MB 阈值）+ 4 个小文件：延迟钩子只应对小文件各调一次
        var big = Path.Combine(_l, "big.bin");
        File.WriteAllBytes(big, new byte[5 * 1024 * 1024]);
        for (var i = 0; i < 4; i++)
            File.WriteAllText(Path.Combine(_l, $"s{i}.txt"), "x");
        var actions = new List<ActionItem>
        {
            new(ActionKind.CopyToRemote, "big.bin",
                new FileEntry("big.bin", 5 * 1024 * 1024, DateTime.UtcNow, false)),
        };
        for (var i = 0; i < 4; i++)
            actions.Add(new ActionItem(ActionKind.CopyToRemote, $"s{i}.txt",
                new FileEntry($"s{i}.txt", 1, DateTime.UtcNow, false)));

        SyncExecutor.ParallelCopyDegreeOverride = 4;
        var parallelCount = 0;
        SyncExecutor.BeforeParallelCopyDelay = () => Interlocked.Increment(ref parallelCount);
        try
        {
            using var store = new SqliteStateStore(_db);
            var result = SyncExecutor.Execute(actions, _l, _r, store, Opts([]));

            Assert.Equal(5, result.Copied);
            Assert.Empty(result.Failures);
            Assert.Equal(4, parallelCount);   // 5MB 大文件不进并行桶
            Assert.Equal(5 * 1024 * 1024, new FileInfo(Path.Combine(_r, "big.bin")).Length);
        }
        finally
        {
            SyncExecutor.ParallelCopyDegreeOverride = null;
            SyncExecutor.BeforeParallelCopyDelay = null;
        }
    }
}
