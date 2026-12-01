using DataSys.Core.Exec;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// 回声抑制索引（v1.7.0 从线性扫描升级为哈希索引；v1.7.4 携带写入元数据供核实）。
/// 语义：精确命中 / 事件在受影响目录下 / 事件是受影响路径的祖先目录，三者都算「疑似回声」；
/// 疑似后由 SyncTaskRunner.ChangedSinceWrite 用磁盘元数据核实，元数据对不上 = 用户真改过，绝不吞。
/// </summary>
public class EchoIndexV17Tests
{
    [Fact]
    public void 精确路径命中()
    {
        var idx = EchoIndex.FromPaths([@"C:\r\a.txt"]);
        Assert.True(idx.MightBeEcho(@"C:\r\a.txt"));
    }

    [Fact]
    public void 大小写不敏感()
    {
        var idx = EchoIndex.FromPaths([@"C:\r\a.txt"]);
        Assert.True(idx.MightBeEcho(@"C:\R\A.TXT"));
    }

    [Fact]
    public void 事件在受影响目录下_命中_复制目录场景()
    {
        // 真实引擎复制目录时受影响清单包含目录本身（建目录动作）+ 目录下文件
        var idx = EchoIndex.FromPaths([@"C:\r\d1", @"C:\r\d1\a.txt", @"C:\r\d1\b.txt"]);
        Assert.True(idx.MightBeEcho(@"C:\r\d1"));          // 目录自身事件（精确命中）
        Assert.True(idx.MightBeEcho(@"C:\r\d1\c.log"));    // 目录下其他子项事件（位于受影响目录之下）
    }

    [Fact]
    public void 事件是受影响路径的祖先目录_命中_删除目录场景()
    {
        var idx = EchoIndex.FromPaths([@"C:\r\d1\sub\f.txt"]);
        Assert.True(idx.MightBeEcho(@"C:\r\d1"));
        Assert.True(idx.MightBeEcho(@"C:\r\d1\sub"));
    }

    [Fact]
    public void 非受影响路径_不误伤()
    {
        var idx = EchoIndex.FromPaths([@"C:\r\d1\a.txt"]);
        Assert.False(idx.MightBeEcho(@"C:\r\d2\a.txt"));       // 同名不同目录
        Assert.False(idx.MightBeEcho(@"C:\r\a.txt"));          // 前缀不同
        Assert.False(idx.MightBeEcho(@"C:\r\d1\a.txt.bak"));   // 同名前缀不同文件
    }

    [Fact]
    public void 超上限后_后续路径不再收录_索引不无界增长()
    {
        var paths = Enumerable.Range(0, EchoIndex.MaxEntries + 10)
            .Select(i => $@"C:\r\f{i}.txt");
        var idx = EchoIndex.FromPaths(paths);

        Assert.True(idx.MightBeEcho(@"C:\r\f0.txt"));                              // 上限内：抑制
        Assert.True(idx.MightBeEcho(@"C:\r\f" + (EchoIndex.MaxEntries - 1) + ".txt"));
        Assert.False(idx.MightBeEcho(@"C:\r\f" + EchoIndex.MaxEntries + ".txt"));  // 超限：不收录
    }

    // ---------- v1.7.4：写入元数据核实 ----------

    [Fact]
    public void 元数据核实_文件与写入时一致_不算被改动()
    {
        var f = Path.Combine(Path.GetTempPath(), $"datasync-echo-{Guid.NewGuid():N}.txt");
        File.WriteAllText(f, "hello");
        try
        {
            var w = new AffectedWrite(f, ExpectsExist: true, IsDir: false, Size: 5, MtimeUtc: File.GetLastWriteTimeUtc(f));
            Assert.False(SyncTaskRunner.ChangedSinceWrite(f, w));
        }
        finally { try { File.Delete(f); } catch { } }
    }

    [Fact]
    public void 元数据核实_内容变了_是被用户改过()
    {
        var f = Path.Combine(Path.GetTempPath(), $"datasync-echo-{Guid.NewGuid():N}.txt");
        File.WriteAllText(f, "hello");
        try
        {
            File.WriteAllText(f, "hello-edited-by-user");
            var w = new AffectedWrite(f, ExpectsExist: true, IsDir: false, Size: 5, MtimeUtc: File.GetLastWriteTimeUtc(f));
            Assert.True(SyncTaskRunner.ChangedSinceWrite(f, w));
        }
        finally { try { File.Delete(f); } catch { } }
    }

    [Fact]
    public void 元数据核实_文件被删_是被用户删过()
    {
        var f = Path.Combine(Path.GetTempPath(), $"datasync-echo-{Guid.NewGuid():N}.txt");
        var w = new AffectedWrite(f, ExpectsExist: true, IsDir: false, Size: 5, MtimeUtc: DateTime.UtcNow);
        Assert.True(SyncTaskRunner.ChangedSinceWrite(f, w));   // 文件不存在
    }

    [Fact]
    public void 元数据核实_引擎已删除的路径_不算被改动()
    {
        var f = Path.Combine(Path.GetTempPath(), $"datasync-echo-{Guid.NewGuid():N}.txt");
        var w = AffectedWrite.Gone(f);
        Assert.False(SyncTaskRunner.ChangedSinceWrite(f, w));   // tmp 改名离开/已删除：应当不存在
    }

    [Fact]
    public void 元数据核实_目录仍在_不算被改动_目录没了_是被删过()
    {
        var d = Path.Combine(Path.GetTempPath(), $"datasync-echo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(d);
        try
        {
            var w = AffectedWrite.Dir(d);
            Assert.False(SyncTaskRunner.ChangedSinceWrite(d, w));
            Directory.Delete(d);
            Assert.True(SyncTaskRunner.ChangedSinceWrite(d, w));
        }
        finally { try { Directory.Delete(d, true); } catch { } }
    }

    [Fact]
    public void 已删子树之下_尾随事件按回声()
    {
        var idx = EchoIndex.From([AffectedWrite.Gone(@"C:\r\d1")]);
        Assert.True(idx.UnderDeletedSubtree(@"C:\r\d1\child.txt"));
        Assert.False(idx.MightBeEcho(@"C:\r\d2\child.txt"));
    }
}
