using DataSys.Core.Config;
using DataSys.Core.Model;

namespace DataSys.Tests;

public class TaskConfigStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"datasync-cfg-{Guid.NewGuid():N}.json");

    [Fact]
    public void 配置往返_保留全部字段()
    {
        var tasks = new List<SyncTaskConfig>
        {
            new("工作盘", SyncMode.Bidirectional, @"D:\Work", @"Z:\Work") { DebounceMs = 500, PollIntervalSec = 15 },
            new("只收不发", SyncMode.ToLocal, @"D:\In", @"Z:\Out")
            {
                Enabled = false,
                ExcludePatterns = ["*.tmp", "build/*"],
                VerifyAfterCopy = false,
            },
        };

        TaskConfigStore.Save(_path, tasks);
        var loaded = TaskConfigStore.Load(_path);

        Assert.Equal(2, loaded.Count);
        var first = loaded[0];
        Assert.Equal("工作盘", first.Name);
        Assert.Equal(SyncMode.Bidirectional, first.Mode);
        Assert.Equal(@"D:\Work", first.LocalPath);
        Assert.Equal(@"Z:\Work", first.RemotePath);
        Assert.Equal(500, first.DebounceMs);
        Assert.Equal(15, first.PollIntervalSec);
        Assert.True(first.Enabled);

        var second = loaded[1];
        Assert.Equal(SyncMode.ToLocal, second.Mode);
        Assert.False(second.Enabled);
        Assert.False(second.VerifyAfterCopy);
        Assert.Contains("*.tmp", second.ExcludePatterns);
    }

    [Fact]
    public void 配置文件不存在时返回空列表()
    {
        Assert.Empty(TaskConfigStore.Load(_path));
    }

    [Fact]
    public void 模式序列化为中文名可读字符串()
    {
        TaskConfigStore.Save(_path, [new("t", SyncMode.ToRemote, @"D:\A", @"E:\B")]);
        var json = File.ReadAllText(_path);

        Assert.Contains("ToRemote", json);   // 枚举名可读，不落数字
    }

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
    }
}
