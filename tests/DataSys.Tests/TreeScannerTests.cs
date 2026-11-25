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

    // ---------- 空壳目录（v1.7.0 P1：嵌套空壳也必须一并丢弃，与遍历顺序无关） ----------

    [Fact]
    public void 仅含被排除子项的目录_整体丢弃()
    {
        CreateFile("shell/skip.tmp");
        var matcher = new ExcludeMatcher(["*.tmp"]);

        var tree = TreeScanner.Scan(_root, matcher);

        Assert.DoesNotContain("shell", tree.Keys);
        Assert.DoesNotContain("shell/skip.tmp", tree.Keys);
    }

    [Fact]
    public void 嵌套空壳_父子目录一并丢弃()
    {
        // shell 只含 inner，inner 只含被排除文件：两层都是空壳
        CreateFile("shell/inner/skip.tmp");
        var matcher = new ExcludeMatcher(["*.tmp"]);

        var tree = TreeScanner.Scan(_root, matcher);

        Assert.DoesNotContain("shell/inner", tree.Keys);
        Assert.DoesNotContain("shell", tree.Keys);   // 旧实现按插入序逐个判定：先看 shell 时 inner 还在 → shell 被误判为「真目录」保留
    }

    [Fact]
    public void 含真实文件的目录_保留_空壳邻居不受影响()
    {
        CreateFile("shell/skip.tmp");
        CreateFile("real/keep.txt");
        var matcher = new ExcludeMatcher(["*.tmp"]);

        var tree = TreeScanner.Scan(_root, matcher);

        Assert.Contains("real", tree.Keys);
        Assert.Contains("real/keep.txt", tree.Keys);
        Assert.DoesNotContain("shell", tree.Keys);
    }

    [Fact]
    public void 真空目录_保留()
    {
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None);

        Assert.Contains("empty", tree.Keys);   // 真空目录参与同步（需建到对端）
    }

    [Fact]
    public void 重解析点_junction_按排除项处理_不穿透不误删外壳()
    {
        // junction 不需要管理员权限即可创建；扫描必须跳过（防循环/防穿透），
        // 且记为「被排除子项」：只含 junction 的目录按空壳丢弃，语义与被排除文件一致
        var target = Path.Combine(_root, "real-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "f.txt"), "x");
        RunMkLinkJunction(Path.Combine(_root, "link"), target);

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None);

        Assert.DoesNotContain("link", tree.Keys);
        Assert.DoesNotContain("link/f.txt", tree.Keys);   // 不穿透
        Assert.Contains("real-target", tree.Keys);
        Assert.Contains("real-target/f.txt", tree.Keys);
    }

    // ---------- 扫描完整性（v1.7.2）：残缺的快照会被比对器当成「这一端已删除」并向对端传播 ----------

    [Fact]
    public void 扫描期间根目录失联_整轮失败而非带着残缺快照返回()
    {
        // 用目录联接当「盘」：枚举器打开过根目录句柄后，靠句柄照样读完全部条目、不报任何错——
        // 所以「盘被拔 / 映射盘断线」时扫描不会自己失败。完整性必须由扫描器读完之后复核
        var real = Path.Combine(_root, "real");
        for (var d = 0; d < 5; d++)
            CreateFile($"real/dir{d}/f.txt");
        var link = Path.Combine(_root, "link");
        RunMkLinkJunction(link, real);
        try
        {
            var directoryReports = 0;

            var ex = Assert.Throws<DirectoryNotFoundException>(() =>
                TreeScanner.Scan(link, ExcludeMatcher.None, onDirectory: _ =>
                {
                    // 第 1 次上报的是根目录自己（此时枚举器尚未打开它）；第 2 次是进入第一个子目录
                    if (++directoryReports != 2) return;
                    Directory.Delete(link);   // 「盘」消失：之后路径再也解析不到
                }));

            Assert.Contains(link, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
        }
    }

    [Fact]
    public void 扫描完整性复核_计划递归却没读到内容_目录里现在确有文件_判定扫描不完整()
    {
        CreateFile("skipped/a.txt");

        var ex = Assert.Throws<IOException>(() =>
            TreeScanner.VerifyScanComplete(_root, [Path.Combine(_root, "skipped")], new HashSet<string>()));

        Assert.Contains("skipped", ex.Message);
    }

    [Fact]
    public void 扫描完整性复核_空目录_扫描期间被删除的目录_读到过内容的目录_都不算残缺()
    {
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        var ex = Record.Exception(() => TreeScanner.VerifyScanComplete(_root,
            [
                Path.Combine(_root, "empty"),
                Path.Combine(_root, "deleted-during-scan"),        // 从未创建 = 扫描期间被用户删掉
                Path.Combine(_root, "observed-but-gone-now"),      // 读到过内容：不必再看磁盘
            ],
            new HashSet<string> { Path.Combine(_root, "observed-but-gone-now") }));

        Assert.Null(ex);
    }

    [Fact]
    public void 扫描期间子目录被用户删除_不出现快照里_也不被完整性复核误判为残缺()
    {
        CreateFile("doomed/a.txt");
        CreateFile("doomed/b.txt");
        CreateFile("keep/k.txt");

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None, onDirectory: dir =>
        {
            // 此刻该目录已排队、尚未被打开：模拟它在扫描中途被删除（枚举器对这种情况静默跳过）
            if (Path.GetFileName(dir) == "doomed") Directory.Delete(dir, recursive: true);
        });

        // 目录条目本身在列出时已进快照（下一轮自然清掉）；里面的文件没读到，也不该被当成残缺快照
        Assert.DoesNotContain("doomed/a.txt", tree.Keys);
        Assert.DoesNotContain("doomed/b.txt", tree.Keys);
        Assert.Contains("keep/k.txt", tree.Keys);
    }

    private static void RunMkLinkJunction(string linkPath, string targetPath)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit(10_000);
        Assert.True(Directory.Exists(linkPath), "junction 创建失败（mklink /J 需要可用）");
    }
}
