using DataSys.Core.Model;
using DataSys.Core.State;
using Microsoft.Data.Sqlite;

namespace DataSys.Tests;

/// <summary>
/// v1.7.0 P2：基线常驻内存（CachedStateStore）。每轮通道都把整份基线从 SQLite 全量读出
/// （实测 60 万行每次 0.7~0.8 秒、分配 104MB，30 秒轮询任务常驻付费）。
/// 缓存层：首次加载后驻留内存，Upsert/Remove 写穿落库并同步缓存，落库时机与语义不变。
/// </summary>
public class CachedStoreV17Tests
{
    private sealed class CountingStore(IStateStore inner) : IStateStore
    {
        public int LoadCalls { get; private set; }
        public Dictionary<string, FileEntry> LoadBaseline()
        {
            LoadCalls++;
            return inner.LoadBaseline();
        }
        public void Upsert(IEnumerable<FileEntry> entries) => inner.Upsert(entries);
        public void Remove(IEnumerable<string> relPaths) => inner.Remove(relPaths);
    }

    private static FileEntry Entry(string path) =>
        new(path, 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), false);

    [Fact]
    public void 第二次加载_不再读库()
    {
        var db = Path.Combine(Path.GetTempPath(), $"datasync-cache-{Guid.NewGuid():N}.db");
        var inner = new CountingStore(new SqliteStateStore(db));
        using var cached = new CachedStateStore(inner);

        cached.LoadBaseline();
        cached.LoadBaseline();
        cached.LoadBaseline();

        Assert.Equal(1, inner.LoadCalls);   // 旧实现每次通道都全量读库
    }

    [Fact]
    public void Upsert与Remove_写穿落库且缓存同步()
    {
        var db = Path.Combine(Path.GetTempPath(), $"datasync-cache-{Guid.NewGuid():N}.db");
        var inner = new CountingStore(new SqliteStateStore(db));
        using var cached = new CachedStateStore(inner);

        var first = cached.LoadBaseline();
        cached.Upsert([Entry("keep.txt"), Entry("gone.txt")]);
        cached.Remove(["gone.txt"]);

        Assert.Equal(1, inner.LoadCalls);
        Assert.True(first.ContainsKey("keep.txt"));    // 缓存与落库同帧更新
        Assert.False(first.ContainsKey("gone.txt"));
        Assert.DoesNotContain("GONE.TXT", first.Keys); // 大小写不敏感移除
    }

    [Fact]
    public void 落库真实生效_新实例可见_重启语义不变()
    {
        var db = Path.Combine(Path.GetTempPath(), $"datasync-cache-{Guid.NewGuid():N}.db");
        using (var cached = new CachedStateStore(new SqliteStateStore(db)))
        {
            cached.LoadBaseline();
            cached.Upsert([Entry("persist.txt")]);
        }

        // 模拟重启：全新的缓存层 + 全新的库连接，数据必须来自磁盘
        using (var fresh = new CachedStateStore(new SqliteStateStore(db)))
        {
            var loaded = fresh.LoadBaseline();
            Assert.True(loaded.ContainsKey("persist.txt"));
        }
        SqliteConnection.ClearAllPools();   // 连接已全部 Dispose，清池兜底后才能删库文件
        File.Delete(db);
    }
}
