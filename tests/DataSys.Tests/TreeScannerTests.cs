using DataSys.Core.Model;
using DataSys.Core.Scan;

namespace DataSys.Tests;

public class TreeScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-scan-{Guid.NewGuid():N}");

    private string CreateFile(string relPath, string content = "x", DateTime? mtime = null)
    {
        var full = Path.Combine(_root, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        if (mtime.HasValue) File.SetLastWriteTimeUtc(full, mtime.Value);
        return full;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响断言 */ }
    }

    [Fact]
    public void 递归扫描返回全部文件与目录并以正斜杠为相对路径()
    {
        CreateFile("a.txt", "aaa");
        CreateFile("sub/b.txt", "bb");
        CreateFile("sub/deep/c.txt", "ccc");

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None);

        Assert.True(tree["a.txt"].IsDir == false);
        Assert.Equal(3, tree["a.txt"].Size);
        Assert.Contains("sub", tree.Keys);                       // 目录也在快照里
        Assert.Contains("sub/deep", tree.Keys);
        Assert.True(tree["sub"].IsDir);
    }

    [Fact]
    public void 扫描记录大小与修改时间()
    {
        var t = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        CreateFile("f.bin", "12345", t);

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None);

        Assert.Equal(5, tree["f.bin"].Size);
        Assert.Equal(t, tree["f.bin"].MtimeUtc);
    }

    [Fact]
    public void 排除规则在扫描时生效()
    {
        CreateFile("keep.txt");
        CreateFile("skip.tmp");
        CreateFile("sub/inner.log");
        var matcher = new ExcludeMatcher(["*.tmp", "sub/*"]);

        var tree = TreeScanner.Scan(_root, matcher);

        Assert.Contains("keep.txt", tree.Keys);
        Assert.DoesNotContain("skip.tmp", tree.Keys);
        Assert.DoesNotContain("sub", tree.Keys);                 // 子目录整体被排除后不再出现
        Assert.DoesNotContain("sub/inner.log", tree.Keys);
    }

    [Fact]
    public void 根目录不存在时抛出DirectoryNotFoundException()
    {
        Assert.Throws<DirectoryNotFoundException>(
            () => TreeScanner.Scan(Path.Combine(_root, "no-such-dir"), ExcludeMatcher.None));
    }

    [Fact]
    public void 扫描进度回调_逐条目上报计数_最终等于收录条目总数()
    {
        CreateFile("a.txt", "aaa");
        CreateFile("sub/b.txt", "bb");
        CreateFile("sub/deep/c.txt", "ccc");

        var calls = new List<int>();
        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None, calls.Add);

        Assert.Equal(5, tree.Count);                       // a + sub + sub/b + sub/deep + sub/deep/c
        Assert.Equal(5, calls.Last());                     // 最终计数 = 收录条目总数
        Assert.Equal(calls.Count, calls.Distinct().Count());   // 单调不重复
        Assert.True(calls.SequenceEqual(calls.OrderBy(x => x)));   // 递增
    }
}
