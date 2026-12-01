using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Hashing;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>哈希校验：按需哈希（size 同 + mtime 变 → 哈希裁决）+ 复制中计算 + 复制后回读校验。</summary>
public class HashTests : IDisposable
{
    private readonly string _local = Mk("l");
    private readonly string _remote = Mk("r");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-hash-{Guid.NewGuid():N}.db");

    private static string Mk(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-hash-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    private string L(string rel) => Path.Combine(_local, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_remote, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    [Fact]
    public void 相同内容哈希一致_不同内容哈希不同()
    {
        var a = Path.Combine(_local, "a.txt");
        var b = Path.Combine(_local, "b.txt");
        var c = Path.Combine(_local, "c.txt");
        File.WriteAllText(a, "same");
        File.WriteAllText(b, "same");
        File.WriteAllText(c, "different");

        Assert.Equal(FileHasher.HashFile(a), FileHasher.HashFile(b));
        Assert.NotEqual(FileHasher.HashFile(a), FileHasher.HashFile(c));
        Assert.Equal(64, FileHasher.HashFile(a)!.Length);   // SHA-256 hex
    }

    [Fact]
    public void 状态库哈希字段往返()
    {
        using var store = new SqliteStateStore(_db);
        store.Upsert([new FileEntry("a.txt", 3, DateTime.UtcNow, false, "ABC123")]);

        Assert.Equal("ABC123", store.LoadBaseline()["a.txt"].Hash);
    }

    [Fact]
    public void 执行器复制后_基线条目携带SHA256()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("a.txt"), "content");

        var result = SyncExecutor.Execute(
            [new ActionItem(ActionKind.CopyToRemote, "a.txt",
                new FileEntry("a.txt", 7, File.GetLastWriteTimeUtc(L("a.txt")), false))],
            _local, _remote, store);

        Assert.Equal(1, result.Copied);
        var hash = store.LoadBaseline()["a.txt"].Hash;
        Assert.NotNull(hash);
        Assert.Equal(FileHasher.HashFile(L("a.txt")), hash);
    }

    [Fact]
    public void 网盘假变更_内容没变仅时间戳变_不复制且基线刷新()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("a.txt"), "stable-content");
        SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);
        Assert.Equal("stable-content", File.ReadAllText(R("a.txt")));

        // 模拟网盘把远程文件时间戳碰了一下（内容未变）
        var newMtime = DateTime.UtcNow.AddHours(3);
        File.SetLastWriteTimeUtc(R("a.txt"), newMtime);

        var pass = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);

        Assert.Equal(0, pass.Copied);   // 哈希裁决：内容没变 → 不复制
        // 被碰的时间戳被写回基线原值 → 远程与基线重新一致
        Assert.Equal(store.LoadBaseline()["a.txt"].MtimeUtc, File.GetLastWriteTimeUtc(R("a.txt")));
        var next = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);
        Assert.Equal(0, next.Copied + next.Deleted + next.Conflicts);
    }

    [Fact]
    public void 内容真变了但大小相同_哈希判定为修改并复制()
    {
        using var store = new SqliteStateStore(_db);
        File.WriteAllText(L("a.txt"), "v1x");
        SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);

        File.WriteAllText(R("a.txt"), "v2x");   // 同尺寸不同内容
        File.SetLastWriteTimeUtc(R("a.txt"), DateTime.UtcNow.AddHours(1));

        var pass = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None);

        Assert.Equal(1, pass.Copied);
        Assert.Equal("v2x", File.ReadAllText(L("a.txt")));
    }

    /// <summary>慢速流：每次 Read 最多给 1KB 并停 30 毫秒（模拟网络盘慢读）。</summary>
    private sealed class SlowStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Thread.Sleep(30);
            var n = Math.Min(count, 1024);
            n = Math.Min(n, data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>v1.7.4：大文件哈希必须可被取消——读一整份文件期间不能对停止/编辑任务毫无响应。</summary>
    [Fact]
    public void 哈希读取中途取消_抛出取消异常()
    {
        var data = new byte[64 * 1024];
        new Random(7).NextBytes(data);
        using var cts = new CancellationTokenSource(300);   // 64KB / 1KB 每 30ms ≈ 2s，300ms 时取消

        Assert.Throws<OperationCanceledException>(() => FileHasher.HashStream(new SlowStream(data), cts.Token));
    }
}
