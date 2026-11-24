using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// v1.7.0 P2：回声抑制清单从「线性扫描 string[]」升级为哈希索引。
/// 旧实现每来一个 watcher 事件都对全部受影响路径做 StartsWith 线性扫描
/// （首轮 60 万文件时每个事件都是 O(60万)），且不设上限、常驻整轮全部路径。
/// 语义：精确命中 / 事件在受影响目录下 / 事件是受影响路径的祖先目录，三者都算回声。
/// </summary>
public class EchoIndexV17Tests
{
    [Fact]
    public void 精确路径命中()
    {
        var idx = EchoIndex.From([@"C:\r\a.txt"]);
        Assert.True(idx.IsEcho(@"C:\r\a.txt"));
    }

    [Fact]
    public void 大小写不敏感()
    {
        var idx = EchoIndex.From([@"C:\r\a.txt"]);
        Assert.True(idx.IsEcho(@"C:\R\A.TXT"));
    }

    [Fact]
    public void 事件在受影响目录下_命中_复制目录场景()
    {
        // 真实引擎复制目录时受影响清单包含目录本身（建目录动作）+ 目录下文件
        var idx = EchoIndex.From([@"C:\r\d1", @"C:\r\d1\a.txt", @"C:\r\d1\b.txt"]);
        Assert.True(idx.IsEcho(@"C:\r\d1"));          // 目录自身事件（精确命中）
        Assert.True(idx.IsEcho(@"C:\r\d1\c.log"));    // 目录下其他子项事件（位于受影响目录之下）
    }

    [Fact]
    public void 事件是受影响路径的祖先目录_命中_删除目录场景()
    {
        var idx = EchoIndex.From([@"C:\r\d1\sub\f.txt"]);
        Assert.True(idx.IsEcho(@"C:\r\d1"));
        Assert.True(idx.IsEcho(@"C:\r\d1\sub"));
    }

    [Fact]
    public void 非受影响路径_不误伤()
    {
        var idx = EchoIndex.From([@"C:\r\d1\a.txt"]);
        Assert.False(idx.IsEcho(@"C:\r\d2\a.txt"));       // 同名不同目录
        Assert.False(idx.IsEcho(@"C:\r\a.txt"));          // 前缀不同
        Assert.False(idx.IsEcho(@"C:\r\d1\a.txt.bak"));   // 同名前缀不同文件
    }

    [Fact]
    public void 超上限后_后续路径不再收录_索引不无界增长()
    {
        var paths = Enumerable.Range(0, EchoIndex.MaxEntries + 10)
            .Select(i => $@"C:\r\f{i}.txt");
        var idx = EchoIndex.From(paths);

        Assert.True(idx.IsEcho(@"C:\r\f0.txt"));                              // 上限内：抑制
        Assert.True(idx.IsEcho(@"C:\r\f" + (EchoIndex.MaxEntries - 1) + ".txt"));
        Assert.False(idx.IsEcho(@"C:\r\f" + EchoIndex.MaxEntries + ".txt"));  // 超限：不收录
    }
}
