using System.Diagnostics;
using System.Security.Cryptography;
using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Hashing;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;
using Exec = DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>
/// v1.6.0 大树性能专项：哈希裁决两侧并行。旧实现本地全部哈希完再哈希远程，
/// 网络盘哈希是 IO 延迟主导（每文件一次全量读取），两侧并行后墙钟 ≈ 较慢一侧。
/// 用 FileHasher 测试接缝注入 150ms/文件的慢哈希模拟网络延迟（返回真实哈希，语义不变）。
/// </summary>
[Collection("ui-serial")]
public class ParallelHashV16Tests : IDisposable
{
    private const int FilesPerSide = 20;
    private const int SlowMs = 150;
    private static readonly DateTime Stamp = new(2026, 11, 19, 8, 0, 0, DateTimeKind.Utc);

    private readonly string _local = TempDir("local");
    private readonly string _remote = TempDir("remote");
    private readonly string _db = TempFile("state.db");
    private readonly SqliteStateStore _store;

    public ParallelHashV16Tests()
    {
        Directory.CreateDirectory(_local);
        Directory.CreateDirectory(_remote);
        _store = new SqliteStateStore(_db);
        for (var i = 0; i < FilesPerSide; i++)
            File.WriteAllText(Path.Combine(_local, $"f{i:00}.txt"), $"content-{i}");
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-phash-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-phash-{Guid.NewGuid():N}-{name}");

    private static string RealHash(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    /// <summary>记录哈希裁决窗口（首个/最后一个「哈希了第 N 个文件」的 Diff 报告；ScannedItems≥1 区别于阶段起始报告）。</summary>
    private sealed class HashTimingCollector : IProgress<Exec.SyncPassProgress>
    {
        public DateTime? FirstHashUtc;
        public DateTime? LastHashUtc;

        public void Report(Exec.SyncPassProgress value)
        {
            if (value.Phase != Exec.SyncProgressPhase.Diff || value.ScannedItems < 1) return;
            var now = DateTime.UtcNow;
            FirstHashUtc ??= now;
            LastHashUtc = now;
        }
    }

    [Fact]
    public void 哈希裁决两侧并行_墙钟接近较慢一侧而非两侧之和()
    {
        // 首轮（本→远）真实复制：基线带上源哈希，满足第二轮的哈希裁决条件
        SyncPass.Run(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None);

        // 双侧触碰 mtime（size 不变、超容差）→ 第二轮对两侧共 40 个文件做哈希裁决
        for (var i = 0; i < FilesPerSide; i++)
        {
            File.SetLastWriteTimeUtc(Path.Combine(_local, $"f{i:00}.txt"), Stamp);
            File.SetLastWriteTimeUtc(Path.Combine(_remote, $"f{i:00}.txt"), Stamp);
        }

        var collector = new HashTimingCollector();

        var sw = Stopwatch.StartNew();
        var result = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, _store, ExcludeMatcher.None,
            new SyncPassOptions
            {
                Progress = collector,
                HashFile = (path, _) =>   // v2.0.0 S1-b：接缝改为按次注入（原为进程级静态 FileHasher.HashOverride）
                {
                    Thread.Sleep(SlowMs);   // 模拟网络盘逐文件慢读取
                    return RealHash(path);  // 语义保持：返回真实哈希（假变更自愈照常工作）
                },
            });
        sw.Stop();

        Assert.NotNull(collector.FirstHashUtc);
        Assert.NotNull(collector.LastHashUtc);
        var hashWallMs = (collector.LastHashUtc!.Value - collector.FirstHashUtc!.Value).TotalMilliseconds;
        var maxSideMs = FilesPerSide * (double)SlowMs;   // 较慢一侧 ≈ 3s（两侧对称）

        // 正确性不因并行改变：假变更自愈，零冲突零复制零失败
        Assert.Equal(0, result.Copied + result.Conflicts);
        Assert.Empty(result.Failures);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "假变更自愈应完成，无重试悬挂");

        Assert.True(hashWallMs <= maxSideMs * 1.7,
            $"哈希裁决应两侧并行（墙钟 ≤ 1.7×较慢一侧 {maxSideMs:F0}ms），实际 {hashWallMs:F0}ms（顺序应为 ~{FilesPerSide * 2 * SlowMs}ms）");
    }
}
