using DataSys.Core;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>v2.0.0 S1-b：哈希函数经 SyncPassOptions.HashFile 注入（替代已删除的进程级静态
/// FileHasher.HashOverride）。注入固定哈希后，首同步内容比对按「两端一致」处理，
/// 基线记录的哈希必须正是注入值——证明通道全程走的是注入函数；不注入时仍走真实 SHA-256。</summary>
[Collection("ui-serial")]
public class HashSeamTests
{
    private static (string Root, string Local, string Remote) NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hashseam-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        return (root, local, remote);
    }

    [Fact]
    public void 注入的哈希函数_贯穿首同步内容比对_基线记录注入值()
    {
        var (root, local, remote) = NewRoot();
        var store = new SqliteStateStore(Path.Combine(root, "state.db"));
        try
        {
            // 同尺寸 + mtime 差 3 小时（越出 2 秒容差）+ 无基线 → 命中首同步内容比对
            File.WriteAllText(Path.Combine(local, "a.txt"), "abcdef");
            File.WriteAllText(Path.Combine(remote, "a.txt"), "abcdef");
            File.SetLastWriteTimeUtc(Path.Combine(local, "a.txt"), DateTime.UtcNow.AddHours(-3));
            File.SetLastWriteTimeUtc(Path.Combine(remote, "a.txt"), DateTime.UtcNow.AddHours(-6));

            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store,
                ExcludeMatcher.None,
                new SyncPassOptions { HashFile = (_, _) => "ff" });

            Assert.Equal(0, result.Conflicts);          // 注入哈希相等 → 判「两端一致」，不产生冲突副本
            Assert.Equal(0, result.Failures.Count);
            var baseline = store.LoadBaseline();
            Assert.True(baseline.TryGetValue("a.txt", out var entry), "一致路径应补记基线");
            Assert.Equal("ff", entry.Hash);              // 基线里的哈希正是注入值 → 通道用了注入函数
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 不注入_仍走真实SHA256_占位注入值不会被采信()
    {
        var (root, local, remote) = NewRoot();
        var store = new SqliteStateStore(Path.Combine(root, "state.db"));
        try
        {
            File.WriteAllText(Path.Combine(local, "b.txt"), "content-one");
            File.WriteAllText(Path.Combine(remote, "b.txt"), "content-one");
            File.SetLastWriteTimeUtc(Path.Combine(local, "b.txt"), DateTime.UtcNow.AddHours(-3));
            File.SetLastWriteTimeUtc(Path.Combine(remote, "b.txt"), DateTime.UtcNow.AddHours(-6));

            // 注入 null（默认）→ 真实哈希两端一致 → 零冲突补基线，且基线哈希 == 真实 SHA-256
            var realHash = DataSys.Core.Hashing.FileHasher.HashFile(Path.Combine(local, "b.txt"));
            var result = SyncPass.Run(SyncMode.Bidirectional, local, remote, store,
                ExcludeMatcher.None, new SyncPassOptions());

            Assert.Equal(0, result.Conflicts);
            var baseline = store.LoadBaseline();
            Assert.True(baseline.TryGetValue("b.txt", out var entry));
            Assert.Equal(realHash, entry.Hash);
            Assert.NotEqual("ff", entry.Hash);
        }
        finally
        {
            store.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
