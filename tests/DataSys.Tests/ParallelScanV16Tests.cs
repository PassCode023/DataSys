using System.Diagnostics;
using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;
using Exec = DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>
/// v1.6.0 大树性能专项：双端并行扫描。旧实现本地扫描完再扫远程，扫描墙钟 = 两端之和；
/// 大目录（120 万级）下扫描是通道耗时大头，并行后墙钟 ≈ 较慢一端。
/// 计时口径：进度事件里首个 Scan 报告 → 首个 Diff 报告之间为扫描墙钟（参照同目录预热后的单端耗时）。
/// </summary>
public class ParallelScanV16Tests : IDisposable
{
    private const int FilesPerSide = 30_000;
    private static readonly DateTime Stamp = new(2026, 11, 19, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _local = TempDir("local");
    private readonly string _remote = TempDir("remote");
    private readonly string _db = TempFile("state.db");
    private readonly SqliteStateStore _store;

    public ParallelScanV16Tests()
    {
        Directory.CreateDirectory(_local);
        Directory.CreateDirectory(_remote);
        _store = new SqliteStateStore(_db);
        // 两端放完全一致的文件（首扫两两一致 → 全部 MarkSynced，执行阶段零文件 IO，只测扫描）
        var content = "parallel-scan"u8.ToArray();
        for (var i = 0; i < FilesPerSide; i++)
        {
            var a = Path.Combine(_local, $"f{i:00000}.txt");
            var b = Path.Combine(_remote, $"f{i:00000}.txt");
            File.WriteAllBytes(a, content);
            File.WriteAllBytes(b, content);
            File.SetLastWriteTimeUtc(a, Stamp);
            File.SetLastWriteTimeUtc(b, Stamp);
        }
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-pscan-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-pscan-{Guid.NewGuid():N}-{name}");

    /// <summary>记录首个 Scan 报告与首个 Diff 报告时刻（报告经 SyncPass 进度锁串行，收集器无需加锁）。</summary>
    private sealed class ScanTimingCollector : IProgress<Exec.SyncPassProgress>
    {
        public DateTime? FirstScanUtc;
        public DateTime? FirstDiffUtc;

        public void Report(Exec.SyncPassProgress value)
        {
            var now = DateTime.UtcNow;
            if (value.Phase == Exec.SyncProgressPhase.Scan) FirstScanUtc ??= now;
            else if (value.Phase == Exec.SyncProgressPhase.Diff) FirstDiffUtc ??= now;
        }
    }

    [Fact]
    public void 双端扫描并行_扫描墙钟接近较慢一端而非两端之和()
    {
        // 参照：预热缓存后逐端扫描耗时（旧实现顺序扫描 ≈ 两端之和）
        var sw = Stopwatch.StartNew();
        TreeScanner.Scan(_local, ExcludeMatcher.None);
        var refLocal = sw.ElapsedMilliseconds;
        sw.Restart();
        TreeScanner.Scan(_remote, ExcludeMatcher.None);
        var refRemote = sw.ElapsedMilliseconds;
        var maxSideMs = Math.Max(200, Math.Max(refLocal, refRemote));   // 下限 200ms 防抖：太小则抖动占比过高

        var collector = new ScanTimingCollector();
        var result = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, _store, ExcludeMatcher.None,
            new SyncPassOptions { Progress = collector });

        Assert.NotNull(collector.FirstScanUtc);
        Assert.NotNull(collector.FirstDiffUtc);
        var scanWallMs = (collector.FirstDiffUtc!.Value - collector.FirstScanUtc!.Value).TotalMilliseconds;

        // 正确性不因并行改变
        Assert.Equal(FilesPerSide * 2, result.ScannedEntries);
        Assert.Equal(0, result.Copied);   // 两端一致 → 全部补记，零复制

        Assert.True(scanWallMs <= maxSideMs * 1.7,
            $"双端扫描应并行（墙钟 ≤ 1.7×较慢单端 {maxSideMs}ms），实际 {scanWallMs:F0}ms" +
            $"（单端参照 local={refLocal}ms remote={refRemote}ms，顺序扫描应为 ~{refLocal + refRemote}ms）");
    }
}
