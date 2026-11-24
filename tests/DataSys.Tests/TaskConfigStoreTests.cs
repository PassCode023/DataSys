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

    [Fact]
    public void 手写配置_小写字段名_大小写不敏感可读()
    {
        // 用户按注释文档手写小写 "tasks"/"name" 也必须能读出（静默 0 任务是实测踩过的坑）
        const string json = """
            {
              "tasks": [
                { "name": "手写任务", "mode": "Bidirectional",
                  "localPath": "D:\\TestSrc", "remotePath": "E:\\TestDes", "enabled": true }
              ]
            }
            """;
        File.WriteAllText(_path, json);

        var loaded = TaskConfigStore.Load(_path);

        Assert.Single(loaded);
        Assert.Equal("手写任务", loaded[0].Name);
        Assert.Equal(@"D:\TestSrc", loaded[0].LocalPath);
        Assert.True(loaded[0].Enabled);
    }

    [Fact]
    public void 配置损坏_备份原件并按空配置启动_不再每次启动报错()
    {
        File.WriteAllText(_path, "{ \"tasks\": [ { \"Name\": \"坏文档\" ");   // 半截 JSON（模拟写一半断电）

        var loaded = TaskConfigStore.Load(_path);

        Assert.Empty(loaded);                                              // 按空配置启动
        var dir = Path.GetDirectoryName(_path)!;
        var backup = Directory.GetFiles(dir, Path.GetFileName(_path) + ".bad-*");
        Assert.Single(backup);                                             // 原件已备份
        Assert.Contains("坏文档", File.ReadAllText(backup[0]));            // 备份里是原始内容
        File.Delete(backup[0]);
    }

    [Fact]
    public void 保存_原子替换_不留临时文件()
    {
        // v1.7.0 P3：写入中断电只会留下 .tmp 半截文件，tasks.json 本体要么是旧版要么是新版，
        // 不会出现半截 JSON（损坏自愈只是兜底，源头不该制造损坏）
        TaskConfigStore.Save(_path, [new SyncTaskConfig("首版", SyncMode.Bidirectional, @"D:\A", @"E:\A")]);
        TaskConfigStore.Save(_path, [new SyncTaskConfig("第二版", SyncMode.Bidirectional, @"D:\B", @"E:\B")]);

        var dir = Path.GetDirectoryName(_path)!;
        var baseName = Path.GetFileName(_path);
        var mine = Directory.GetFiles(dir)
            .Where(f => Path.GetFileName(f).StartsWith(baseName, StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .OrderBy(n => n)
            .ToArray();
        Assert.Equal([baseName], mine);   // 只有配置本体，没有 .tmp 残留（glob 不用通配符：Windows 8.3 短名会把 json.* 匹配到本体）

        var loaded = TaskConfigStore.Load(_path);   // 内容完整可读
        Assert.Equal("第二版", loaded[0].Name);
    }

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
    }
}
