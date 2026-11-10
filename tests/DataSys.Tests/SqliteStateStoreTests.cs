using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Tests;

public class SqliteStateStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteStateStore _store;

    public SqliteStateStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"datasync-test-{Guid.NewGuid():N}.db");
        _store = new SqliteStateStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_dbPath); } catch { /* 临时文件清理失败不影响断言 */ }
    }

    [Fact]
    public void 空库加载基线返回空字典()
    {
        Assert.Empty(_store.LoadBaseline());
    }

    [Fact]
    public void 写入条目后可完整读回()
    {
        var entry = new FileEntry("docs/readme.md", 123L, new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), IsDir: false);
        _store.Upsert([entry]);

        var baseline = _store.LoadBaseline();

        var loaded = Assert.Contains("docs/readme.md", baseline);
        Assert.Equal(123L, loaded.Size);
        Assert.Equal(entry.MtimeUtc, loaded.MtimeUtc);
        Assert.False(loaded.IsDir);
    }

    [Fact]
    public void 同路径重复写入以后值为准()
    {
        var t1 = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddHours(1);
        _store.Upsert([new FileEntry("a.txt", 1, t1, false)]);
        _store.Upsert([new FileEntry("a.txt", 2, t2, false)]);

        var loaded = _store.LoadBaseline()["a.txt"];

        Assert.Equal(2L, loaded.Size);
        Assert.Equal(t2, loaded.MtimeUtc);
    }

    [Fact]
    public void 删除条目后加载不再包含该路径()
    {
        _store.Upsert([new FileEntry("a.txt", 1, DateTime.UtcNow, false)]);
        _store.Remove(["a.txt"]);

        Assert.Empty(_store.LoadBaseline());
    }

    [Fact]
    public void 路径键大小写不敏感()
    {
        _store.Upsert([new FileEntry("Readme.md", 1, DateTime.UtcNow, false)]);

        Assert.True(_store.LoadBaseline().ContainsKey("readme.MD"));
    }
}
