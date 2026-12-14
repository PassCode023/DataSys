using DataSys.Core.Model;
using DataSys.Core.Scan;

namespace DataSys.Tests;

/// <summary>使用静态测试接缝（TreeScanner.OpenFailureOverride）——归入 ui-serial，与其他接缝使用方串行。</summary>
[Collection("ui-serial")]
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

    /// <summary>相对路径直接由「所在目录的相对路径 + 条目名」拼出，不对每个条目调用 Path.GetRelativePath：
    /// 后者内部对两端各做一次 GetFullPath，路径里带「~」（用户目录的 8.3 短名、名字含 ~ 的文件夹、
    /// Office 锁文件 ~$ 所在目录）时每次都会去磁盘尝试展开短名——基准实测每次调用 0.7~2 毫秒，
    /// 比拼接慢三个数量级。结果必须与系统算法（Path.GetRelativePath 换正斜杠）一字不差，根目录几种常见写法都一样。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("\\")]
    [InlineData("/")]
    public void 相对路径等于系统算法的结果_根目录带或不带末尾分隔符都一致(string rootSuffix)
    {
        CreateFile("a.txt", "aaa");
        CreateFile("sub/b.txt", "bb");
        CreateFile("sub/deep/c.txt", "ccc");
        CreateFile("sub/空 目录/文件 名.txt", "x");
        var root = _root + rootSuffix;

        var tree = TreeScanner.Scan(root, ExcludeMatcher.None);

        Assert.Equal(7, tree.Count);
        foreach (var rel in tree.Keys)
        {
            var full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(Path.GetRelativePath(root, full).Replace('\\', '/'), rel);
        }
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

    /// <summary>v1.7.4：裸名字（不含 /）命中文件夹时，整个子树一并排除。
    /// 旧实现只丢文件夹条目、子项照常收录并被同步到对端（ShouldRecurseIntoEntry 不看排除规则）。</summary>
    [Fact]
    public void 裸名字排除文件夹_整个子树不出现()
    {
        CreateFile("skipme/a.txt");
        CreateFile("skipme/sub/b.txt");
        CreateFile("keep/c.txt");
        CreateFile("top.txt");

        var tree = TreeScanner.Scan(_root, new ExcludeMatcher(["skipme"]));

        Assert.DoesNotContain("skipme", tree.Keys);
        Assert.DoesNotContain("skipme/a.txt", tree.Keys);
        Assert.DoesNotContain("skipme/sub", tree.Keys);
        Assert.DoesNotContain("skipme/sub/b.txt", tree.Keys);
        Assert.Contains("keep/c.txt", tree.Keys);
        Assert.Contains("top.txt", tree.Keys);
    }

    /// <summary>裸名字对深层同名文件夹同样生效（匹配任意层级），且同名文件排除语义不变。</summary>
    [Fact]
    public void 裸名字排除_深层同名文件夹一并排除_同名文件语义不变()
    {
        CreateFile("outer/skipme/inner.txt");
        CreateFile("outer/keep.txt");
        CreateFile("skipme.txt");

        var tree = TreeScanner.Scan(_root, new ExcludeMatcher(["skipme"]));

        Assert.DoesNotContain("outer/skipme", tree.Keys);
        Assert.DoesNotContain("outer/skipme/inner.txt", tree.Keys);
        Assert.Contains("skipme.txt", tree.Keys);   // 裸名字是精确匹配：skipme ≠ skipme.txt（通配请写 skipme*）
        Assert.Contains("outer/keep.txt", tree.Keys);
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
        var unreadable = new List<string>();

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None, onUnreadable: (rel, _) => unreadable.Add(rel));

        Assert.Contains("empty", tree.Keys);   // 真空目录参与同步（需建到对端）
        Assert.Empty(unreadable);              // 真空目录是正常的零条目，不是「读不出来」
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
    public void 扫描期间子目录被用户删除_不出现快照里_也不被误记为读不出来()
    {
        CreateFile("doomed/a.txt");
        CreateFile("doomed/b.txt");
        CreateFile("keep/k.txt");
        var unreadable = new List<string>();

        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None, onDirectory: dir =>
        {
            // 此刻该目录已排队、尚未被打开：模拟它在扫描中途被删除（枚举器报「找不到路径」，不算读不出来）
            if (Path.GetFileName(dir) == "doomed") Directory.Delete(dir, recursive: true);
        }, onUnreadable: (rel, _) => unreadable.Add(rel));

        // 目录条目本身在列出时已进快照（下一轮自然清掉）；里面的文件没读到，也不该被当成残缺快照
        Assert.DoesNotContain("doomed/a.txt", tree.Keys);
        Assert.DoesNotContain("doomed/b.txt", tree.Keys);
        Assert.Contains("keep/k.txt", tree.Keys);
        Assert.Empty(unreadable);   // 「扫描期间被删」不是「读不出来」：不得报成错误
    }

    // ---------- 单目录读错隔离（v1.7.5）：一个目录读不出来不再作废整轮扫描 ----------
    // 现场（v1.7.4）：映射盘上单个目录报「意外的网络错误」，整轮作废、5 秒后从头重扫——
    // 目录持续读不了就一个文件都同步不了。现在读不出来的目录只记录它自己，其余目录照常扫完；
    // 读不出来的子树由通道按「未知」保护（不拷不删、基线不动），见 SyncPassTests。

    /// <summary>现场复现：映射盘上单个目录读失败（Win32 错误 59）。本机造不出网络错误，经测试接缝注入。</summary>
    [Fact]
    public void 子目录读不出来_只记录该目录_其余目录照常扫描()
    {
        CreateFile("flaky/a.txt");
        CreateFile("flaky/deep/b.txt");
        CreateFile("keep/c.txt");
        CreateFile("top.txt");
        using var _ = InjectOpenFailure(dir => dir == Path.Combine(_root, "flaky")
            ? new IOException("出现了意外的网络错误。", unchecked((int)0x8007003B))
            : null);

        var unreadable = new List<(string Rel, Exception Ex)>();
        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None,
            onUnreadable: (rel, ex) => unreadable.Add((rel, ex)));

        var only = Assert.Single(unreadable);
        Assert.Equal("flaky", only.Rel);
        Assert.IsType<IOException>(only.Ex);
        Assert.Contains("keep/c.txt", tree.Keys);        // 其余目录照常扫完
        Assert.Contains("top.txt", tree.Keys);
        Assert.DoesNotContain("flaky/a.txt", tree.Keys);   // 读不出来的子树不在快照里
    }

    /// <summary>真实的系统拒绝（当前用户被 ACL 禁止列目录）：不抛出、记录后继续。</summary>
    [Fact]
    public void 子目录无访问权限_真实的系统拒绝_记录后继续扫描()
    {
        CreateFile("locked/a.txt");
        CreateFile("locked/deep/b.txt");
        CreateFile("keep/c.txt");
        var locked = Path.Combine(_root, "locked");
        using var deny = AclDeny.List(locked);   // Dispose 时还原权限（否则测试类的 Dispose 删不掉临时目录）
        var unreadable = new List<(string Rel, Exception Ex)>();
        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None,
            onUnreadable: (rel, ex) => unreadable.Add((rel, ex)));

        var only = Assert.Single(unreadable);
        Assert.Equal("locked", only.Rel);
        Assert.IsType<UnauthorizedAccessException>(only.Ex);
        Assert.Contains("keep/c.txt", tree.Keys);
        Assert.DoesNotContain("locked/a.txt", tree.Keys);
    }

    /// <summary>根目录自己读不出来 = 没有任何可同步的东西：仍然整轮失败，交上层退避重试。</summary>
    [Fact]
    public void 根目录自身读不出来_整轮失败_交上层退避重试()
    {
        CreateFile("a.txt");
        using var _ = InjectOpenFailure(dir => dir == _root
            ? new IOException("出现了意外的网络错误。", unchecked((int)0x8007003B))
            : null);

        Assert.Throws<IOException>(() => TreeScanner.Scan(_root, ExcludeMatcher.None));
    }

    /// <summary>失联判定看的是「连续」而不是「总数」：零散的读不出来目录再多也要把其余目录扫完。</summary>
    [Fact]
    public void 零散多个目录读不出来_总数超过失联阈值_照样全部记录并扫完()
    {
        var pairs = TreeScanner.MaxConsecutiveUnreadable + 4;
        for (var i = 0; i < pairs; i++)
        {
            CreateFile($"d{i:00}-bad/a.txt");
            CreateFile($"d{i:00}-good/b.txt");
        }
        using var _ = InjectOpenFailure(dir => Path.GetFileName(dir)!.EndsWith("-bad")
            ? new IOException("读不出来")
            : null);

        var unreadable = new List<string>();
        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None, onUnreadable: (rel, _) => unreadable.Add(rel));

        // 目录按字母序列出、后进先出地读：good 与 bad 交替，连续读不出来的数目始终是 1
        Assert.Equal(pairs, unreadable.Count);
        Assert.Equal(pairs, tree.Keys.Count(k => k.EndsWith("-good/b.txt")));
    }

    /// <summary>盘中途失联（映射盘断线/被拔）后再扫下去只是逐目录干等超时：连续读不出来达到阈值、
    /// 且根目录也读不到（v1.7.6 熔断前先复核根）——才是整轮失败。</summary>
    [Fact]
    public void 连续大量目录读不出来_且根目录也不可达_整轮失败而不是逐目录硬扫()
    {
        for (var i = 0; i < TreeScanner.MaxConsecutiveUnreadable; i++)
            CreateFile($"dead{i:00}/a.txt");
        using var _ = InjectOpenFailure(dir => Path.GetFileName(dir)!.StartsWith("dead")
            ? new IOException("出现了意外的网络错误。")
            : null);
        using var __ = InjectRootReachable(() => false);   // 模拟盘已断线：根目录复核也读不到

        var ex = Assert.Throws<IOException>(() => TreeScanner.Scan(_root, ExcludeMatcher.None,
            onUnreadable: (_, _) => { }));

        Assert.Contains("断开", ex.Message);
    }

    /// <summary>v1.7.6（P0）：深度优先下同一父目录里连续弹出的读不出来目录，多半是整片无权限
    /// （任务根下某个目录里有一批 ACL 拒绝的子文件夹），不是盘失联。达到阈值先复核根目录：
    /// 根还能读到就继续把其余目录扫完（这些目录照旧逐个上报，按「未知子树」保护）。
    /// 旧实现直接熔断整轮失败：任务根下有 16 个无权限同级目录就一个文件都同步不了，重试也过不去。</summary>
    [Fact]
    public void 连续大量同级目录读不出来_但根目录仍可读_继续扫完其余目录()
    {
        var badCount = TreeScanner.MaxConsecutiveUnreadable + 4;
        for (var i = 0; i < badCount; i++)
            CreateFile($"denied{i:00}/a.txt");   // 同一父目录下的连续一批（深度优先会连续弹出）
        File.WriteAllText(Path.Combine(_root, "rootfile.txt"), "keep");

        using var _ = InjectOpenFailure(dir =>
            Path.GetFileName(dir)!.StartsWith("denied") ? new UnauthorizedAccessException() : null);

        var unreadable = new List<string>();
        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None, onUnreadable: (rel, _) => unreadable.Add(rel));

        Assert.Equal(badCount, unreadable.Count);                       // 全部上报、按未知子树保护
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_root, "rootfile.txt")));
        Assert.Contains("rootfile.txt", tree.Keys);                     // 其余照常扫完，不整轮失败
    }

    /// <summary>测试接缝：覆盖「根目录是否仍可读」的判定（本机造不出真实断线）。Dispose 时复位。</summary>
    private static IDisposable InjectRootReachable(Func<bool> decide)
    {
        TreeScanner.RootReachableOverride = _ => decide();
        return new ResetSeam(() => TreeScanner.RootReachableOverride = null);
    }

    /// <summary>目录在扫描期间被删除时枚举器报的是「找不到路径」（DirectoryNotFoundException，.NET 10 实测）。
    /// 映射盘也可能把「读不了」报成「找不到」：必须回头再看一眼磁盘——目录还在而且里面有东西，就算读不出来。
    /// 不复核的话，这棵子树会被比对器当成「这一端已删除」并向对端传播（v1.7.2 完整性复核的逐目录版）。</summary>
    [Fact]
    public void 报找不到路径但目录仍在且确有文件_记为读不出来()
    {
        CreateFile("ghost/a.txt");
        using var _ = InjectOpenFailure(dir => dir == Path.Combine(_root, "ghost")
            ? new DirectoryNotFoundException()
            : null);

        var unreadable = new List<(string Rel, Exception Ex)>();
        var tree = TreeScanner.Scan(_root, ExcludeMatcher.None,
            onUnreadable: (rel, ex) => unreadable.Add((rel, ex)));

        var only = Assert.Single(unreadable);
        Assert.Equal("ghost", only.Rel);
        Assert.Contains("ghost", only.Ex.Message);   // 原因里带得出问题的目录
        Assert.DoesNotContain("ghost/a.txt", tree.Keys);
    }

    /// <summary>测试接缝：让指定目录的打开失败（本机造不出网络错误 59 这类故障）。Dispose 时复位。</summary>
    private static IDisposable InjectOpenFailure(Func<string, Exception?> decide)
    {
        TreeScanner.OpenFailureOverride = decide;
        return new ResetSeam(() => TreeScanner.OpenFailureOverride = null);
    }

    private sealed class ResetSeam(Action reset) : IDisposable
    {
        public void Dispose() => reset();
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
