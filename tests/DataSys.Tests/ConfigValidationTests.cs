using DataSys.Core.Config;
using DataSys.Core.History;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>
/// v2.0.2：配置健壮性——手写/损坏 tasks.json 不能绕过路径与数值校验；
/// SyncTaskConfig 的相等按数组内容（Reload 据此判断哪些任务真的变了）；
/// 历史目录名对非法字符/保留名/穿越名安全且不碰撞。
/// </summary>
public class ConfigValidationTests
{
    private static SyncTaskConfig Cfg(string name = "任务", string local = @"D:\A", string remote = @"E:\B")
        => new(name, SyncMode.Bidirectional, local, remote);

    [Fact]
    public void 校验_空任务名与空路径拦截()
    {
        Assert.NotNull(TaskConfigValidator.Validate(Cfg(name: "  ")));
        Assert.NotNull(TaskConfigValidator.Validate(Cfg(local: " ")));
        Assert.NotNull(TaskConfigValidator.Validate(Cfg(remote: "")));
        Assert.NotNull(TaskConfigValidator.Validate(Cfg(local: "bad\0path")));   // 非法路径格式
        Assert.Null(TaskConfigValidator.Validate(Cfg()));
    }

    [Theory]
    [InlineData(@"D:\Data", @"D:\Data", true)]
    [InlineData(@"D:\data\", @"D:\DATA", true)]
    [InlineData(@"D:\Data", @"D:\Data\Sub", true)]
    [InlineData(@"D:\Data\Sub", @"D:\Data", true)]
    [InlineData(@"D:\", @"D:\home", true)]
    [InlineData(@"E:\Work", @"E:\Work2", false)]
    [InlineData(@"C:\Src", @"D:\Dst", false)]
    public void 路径配对校验_相同与嵌套拦截_独立目录通过(string local, string remote, bool shouldReject)
    {
        var error = TaskConfigValidator.ValidatePathPair(local, remote);
        if (shouldReject) Assert.NotNull(error);
        else Assert.Null(error);
    }

    [Fact]
    public void 归一化_越界数值夹取到界面范围()
    {
        var low = Cfg() with
        {
            DebounceMs = 0,
            PollIntervalSec = -3,
            SpeedLimitKBps = -5,
            HistoryMaxVersions = 0,
            HistoryRetentionDays = -7,
            HistoryMaxMB = -1,
        };
        var n = TaskConfigValidator.Normalize(low);
        Assert.Equal(100, n.DebounceMs);
        Assert.Equal(1, n.PollIntervalSec);
        Assert.Equal(0, n.SpeedLimitKBps);
        Assert.Equal(1, n.HistoryMaxVersions);
        Assert.Equal(1, n.HistoryRetentionDays);
        Assert.Equal(0, n.HistoryMaxMB);

        var high = Cfg() with
        {
            DebounceMs = 999_999,
            PollIntervalSec = 99_999,
            SpeedLimitKBps = long.MaxValue,
            HistoryMaxVersions = 99_999,
            HistoryRetentionDays = 99_999,
            HistoryMaxMB = 99_999_999,
        };
        var h = TaskConfigValidator.Normalize(high);
        Assert.Equal(60_000, h.DebounceMs);
        Assert.Equal(3600, h.PollIntervalSec);
        Assert.Equal(1_048_576, h.SpeedLimitKBps);
        Assert.Equal(1000, h.HistoryMaxVersions);
        Assert.Equal(3650, h.HistoryRetentionDays);
        Assert.Equal(1_000_000, h.HistoryMaxMB);
        Assert.Equal(low with { DebounceMs = 100, PollIntervalSec = 1, SpeedLimitKBps = 0, HistoryMaxVersions = 1, HistoryRetentionDays = 1, HistoryMaxMB = 0 }, n);   // 其他字段原样
    }

    [Fact]
    public void 配置相等_按排除规则数组内容比较()
    {
        var a = Cfg() with { ExcludePatterns = ["*.tmp", "build/*"] };
        var b = Cfg() with { ExcludePatterns = ["*.tmp", "build/*"] };
        var c = Cfg() with { ExcludePatterns = ["*.tmp"] };

        Assert.True(a == b);
        Assert.True(a.Equals(b));
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(a != c);
        Assert.False(a.Equals(c));
        Assert.False(a == (Cfg() with { IncrementalSync = true }));
    }

    [Fact]
    public void 历史目录名_普通任务名保持兼容_危险名安全化且不碰撞()
    {
        Assert.Equal("工作盘", HistoryStore.HistoryDirName("工作盘"));   // 既有用户历史目录继续可见

        var root = Path.Combine(Path.GetTempPath(), "datasync-histname-root");
        foreach (var name in new[] { "..", ".", "CON", "NUL", "a:b", "a?b", "name.", "name ", "a/b" })
        {
            var dir = HistoryStore.HistoryDirName(name);
            Assert.False(string.IsNullOrWhiteSpace(dir));
            Assert.NotEqual("..", dir);
            Assert.NotEqual(".", dir);
            Assert.DoesNotContain('/', dir);
            Assert.DoesNotContain('\\', dir);
            Assert.DoesNotContain(':', dir);
            Assert.DoesNotContain('?', dir);
            Assert.Equal(root, Path.GetDirectoryName(Path.Combine(root, dir)), StringComparer.OrdinalIgnoreCase);
        }
        Assert.NotEqual(HistoryStore.HistoryDirName("a:b"), HistoryStore.HistoryDirName("a?b"));
        Assert.NotEqual(HistoryStore.HistoryDirName(".."), HistoryStore.HistoryDirName("."));
        Assert.True(HistoryStore.HistoryDirName(new string('a', 200)).Length <= 73, "超长任务名必须截断到安全长度");
    }
}
