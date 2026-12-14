using System.Diagnostics;
using System.Text.RegularExpressions;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>动作执行器：真实文件系统上的复制/删除/冲突副本/失败收集。</summary>
[Collection("ui-serial")]
public partial class SyncExecutorTests : IDisposable
{
    private readonly string _localRoot = TempDir("local");
    private readonly string _remoteRoot = TempDir("remote");
    private readonly string _dbPath = TempFile("state.db");
    private readonly SqliteStateStore _store;

    public SyncExecutorTests()
    {
        Directory.CreateDirectory(_localRoot);
        Directory.CreateDirectory(_remoteRoot);
        _store = new SqliteStateStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_localRoot, true); } catch { }
        try { Directory.Delete(_remoteRoot, true); } catch { }
        try { File.Delete(_dbPath); } catch { }
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-exec-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-exec-{Guid.NewGuid():N}-{name}");

    private string LocalPath(string rel) => Path.Combine(_localRoot, rel.Replace('/', Path.DirectorySeparatorChar));
    private string RemotePath(string rel) => Path.Combine(_remoteRoot, rel.Replace('/', Path.DirectorySeparatorChar));

    private static FileEntry Entry(string rel, long size = 1, DateTime? mtime = null, bool isDir = false)
        => new(rel, size, mtime ?? new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), isDir);

    private SyncPassResult Execute(params ActionItem[] actions)
        => SyncExecutor.Execute(actions, _localRoot, _remoteRoot, _store);

    [Fact]
    public void 复制到远程_内容与时间戳一致_嵌套父目录自动创建()
    {
        var mtime = new DateTime(2026, 11, 9, 6, 30, 0, DateTimeKind.Utc);
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath("a/b/c.txt"))!);
        File.WriteAllText(LocalPath("a/b/c.txt"), "hello");
        File.SetLastWriteTimeUtc(LocalPath("a/b/c.txt"), mtime);

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "a/b/c.txt", Entry("a/b/c.txt", 5, mtime)));

        Assert.Equal(1, result.Copied);
        Assert.Equal("hello", File.ReadAllText(RemotePath("a/b/c.txt")));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(RemotePath("a/b/c.txt")));
        Assert.Equal(mtime, _store.LoadBaseline()["a/b/c.txt"].MtimeUtc);
    }

    [Fact]
    public void 复制目录条目_在对端创建目录()
    {
        Directory.CreateDirectory(LocalPath("newdir"));

        Execute(new ActionItem(ActionKind.CopyToRemote, "newdir", Entry("newdir", isDir: true)));

        Assert.True(Directory.Exists(RemotePath("newdir")));
        Assert.True(_store.LoadBaseline()["newdir"].IsDir);
    }

    [Fact]
    public void 删除远程_文件被删_基线条目移除()
    {
        File.WriteAllText(RemotePath("x.txt"), "x");

        var result = Execute(new ActionItem(ActionKind.DeleteRemote, "x.txt"));

        Assert.Equal(1, result.Deleted);
        Assert.False(File.Exists(RemotePath("x.txt")));
        Assert.False(_store.LoadBaseline().ContainsKey("x.txt"));
    }

    [Fact]
    public void 删除已不存在的目标_视为成功不抛异常()
    {
        var result = Execute(new ActionItem(ActionKind.DeleteLocal, "gone.txt"));

        Assert.Equal(1, result.Deleted);
    }

    [Fact]
    public void 冲突本地胜_远程旧版存为冲突副本_本地内容落位远程()
    {
        var t = new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("doc.txt"), "local-new");
        File.SetLastWriteTimeUtc(LocalPath("doc.txt"), t);
        File.WriteAllText(RemotePath("doc.txt"), "remote-old");

        var result = Execute(new ActionItem(ActionKind.ConflictLocalWins, "doc.txt", Entry("doc.txt", 9, t)));

        Assert.Equal(1, result.Conflicts);
        Assert.Equal("local-new", File.ReadAllText(RemotePath("doc.txt")));   // 胜方内容落位
        var conflictCopy = Directory.GetFiles(_remoteRoot, "doc.conflict-*.txt").Single();
        Assert.Equal("remote-old", File.ReadAllText(conflictCopy));           // 败方内容保留
        Assert.Matches(ConflictNamePattern(), Path.GetFileName(conflictCopy));
        // 冲突副本不进基线（由默认排除规则排除）
        Assert.DoesNotContain(_store.LoadBaseline().Keys, k => k.StartsWith("doc.conflict-", StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^doc\.conflict-\d{8}-\d{6}\.txt$")]
    private static partial Regex ConflictNamePattern();

    [Fact]
    public void 冲突远程胜_本地旧版存为冲突副本()
    {
        var t = new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("doc.txt"), "local-old");
        File.WriteAllText(RemotePath("doc.txt"), "remote-new");
        File.SetLastWriteTimeUtc(RemotePath("doc.txt"), t);

        var result = Execute(new ActionItem(ActionKind.ConflictRemoteWins, "doc.txt", Entry("doc.txt", 9, t)));

        Assert.Equal(1, result.Conflicts);
        Assert.Equal("remote-new", File.ReadAllText(LocalPath("doc.txt")));
        Assert.Equal("local-old", File.ReadAllText(Directory.GetFiles(_localRoot, "doc.conflict-*.txt").Single()));
    }

    [Fact]
    public void 同名冲突副本已存在时追加序号()
    {
        var t = new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("doc.txt"), "v2");
        File.SetLastWriteTimeUtc(LocalPath("doc.txt"), t);
        File.WriteAllText(RemotePath("doc.txt"), "v1");
        var stamp = t.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        File.WriteAllText(RemotePath($"doc.conflict-{stamp}.txt"), "已有一份");

        Execute(new ActionItem(ActionKind.ConflictLocalWins, "doc.txt", Entry("doc.txt", 2, t)));

        Assert.Equal(2, Directory.GetFiles(_remoteRoot, "doc.conflict-*.txt").Length);
    }

    [Fact]
    public void 源文件被占用_复制失败_进失败列表_基线不更新_无临时文件残留()
    {
        var src = LocalPath("locked.txt");
        File.WriteAllText(src, "data");
        using var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);   // 独占

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "locked.txt", Entry("locked.txt", 4)));

        Assert.Single(result.Failures, f => f.Action.RelPath == "locked.txt");
        Assert.False(_store.LoadBaseline().ContainsKey("locked.txt"));
        Assert.Empty(Directory.GetFiles(_remoteRoot, "*datasync-tmp*", SearchOption.AllDirectories));
    }

    /// <summary>v1.7.4：引擎复制走「临时文件 + 改名」，tmp 触发的监听事件必须纳入回声抑制清单，
    /// 否则每轮有复制的同步后必跟一轮空扫描（v1.7.0 的修复只覆盖直接写入路径）。</summary>
    [Fact]
    public void 复制动作_受影响清单同时含最终路径与临时文件路径()
    {
        File.WriteAllText(LocalPath("a.txt"), "data");

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "a.txt", Entry("a.txt", 4)));

        Assert.Contains(result.AffectedFiles!, w => w.Path == Path.Combine(_remoteRoot, "a.txt"));
        Assert.Contains(result.AffectedFiles!, w => w.Path == Path.Combine(_remoteRoot, "a.txt") + SyncExecutor.TmpSuffix);
    }

    /// <summary>v1.7.6（P0 稳定性守卫）：源文件在复制期间仍在变化（正在录制/下载/追加写入）时，
    /// 拷出去的内容是截断的——必须放弃落位：不覆盖目标、不记基线、不存历史，按失败留给下一轮。
    /// 旧实现基线元数据在复制完成之后才取样（FileInfo 惰性求值），截断文件被记成「已同步」：
    /// 单向模式目标端永远截断，双向模式下一轮把截断文件拷回来覆盖源端。</summary>
    [Fact]
    public void 复制期间源文件仍在变化_放弃落位_基线与历史与目标都不动()
    {
        var src = LocalPath("growing.txt");
        var dst = RemotePath("growing.txt");
        File.WriteAllText(src, "hello");
        File.WriteAllText(dst, "old-content");
        var histDir = TempDir("hist");
        var history = new DataSys.Core.History.HistoryStore(histDir, "t", 10, TimeSpan.FromDays(90));
        try
        {
            SyncExecutor.CopyStabilityHook = path =>
            {
                if (path == src) File.AppendAllText(src, "!!!");   // 复制期间源端又写入了
            };
            var result = SyncExecutor.Execute(
                [new ActionItem(ActionKind.CopyToRemote, "growing.txt", Entry("growing.txt", 5))],
                _localRoot, _remoteRoot, _store,
                new DataSys.Core.SyncPassOptions { History = history });

            Assert.Equal(0, result.Copied);
            var failure = Assert.Single(result.Failures);
            Assert.Contains("仍在变化", failure.Reason);
            Assert.Equal("old-content", File.ReadAllText(dst));                    // 目标没被截断内容覆盖
            Assert.Empty(Directory.GetFiles(_remoteRoot, "*datasync-tmp*", SearchOption.AllDirectories));
            Assert.False(_store.LoadBaseline().ContainsKey("growing.txt"));        // 基线不记未完成复制
            Assert.Empty(Directory.Exists(histDir)                                 // 不存历史（零存档时目录都不会被创建）
                ? Directory.GetFiles(histDir, "*", SearchOption.AllDirectories)
                : []);
        }
        finally
        {
            SyncExecutor.CopyStabilityHook = null;
            try { Directory.Delete(histDir, true); } catch { }
        }
    }

    /// <summary>v1.7.6（P0 历史存档时机）：源文件打不开时，目标旧版不得存进历史库——
    /// 旧实现先存历史再打开源文件，被占用的源文件每轮重试都白存一份相同旧版，
    /// 把真正的历史版本挤出份数上限（大文件还意味着每轮白读白写一遍网络盘）。</summary>
    [Fact]
    public void 源文件被占用_目标旧版不存历史_重试不再白存()
    {
        var src = LocalPath("locked.txt");
        File.WriteAllText(src, "new");
        File.WriteAllText(RemotePath("locked.txt"), "old");
        var histDir = TempDir("hist");
        var history = new DataSys.Core.History.HistoryStore(histDir, "t", 10, TimeSpan.FromDays(90));
        using var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var result = SyncExecutor.Execute(
                [new ActionItem(ActionKind.CopyToRemote, "locked.txt", Entry("locked.txt", 4))],
                _localRoot, _remoteRoot, _store,
                new DataSys.Core.SyncPassOptions { History = history });

            Assert.True(result.Failures.Count == 1, "占用必须记为失败留给重试");
            Assert.Equal("old", File.ReadAllText(RemotePath("locked.txt")));
            Assert.Empty(Directory.Exists(histDir)                                 // 零存档：重试多少轮都不白存
                ? Directory.GetFiles(histDir, "*", SearchOption.AllDirectories)
                : []);
        }
        finally
        {
            lockStream.Dispose();
            try { Directory.Delete(histDir, true); } catch { }
        }
    }

    /// <summary>v1.7.6 收尾（真实 exe 烟测实锤修复）：失败的文件复制必须把 tmp 的回声记录带走
    /// （Gone：清理已把它删掉、「应当不存在」）。否则 tmp 的创建/删除事件每轮都算真实改动，
    /// 500ms 防抖一轮接一轮，完全无视退避节奏（真实 exe 实测 2Hz 重试风暴 + 每轮白存一份历史）。</summary>
    [Fact]
    public void 复制失败_tmp回声按应当不存在记录()
    {
        File.WriteAllText(LocalPath("locked.txt"), "new");
        File.WriteAllText(RemotePath("locked.txt"), "old");
        using var lockStream = new FileStream(RemotePath("locked.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "locked.txt", Entry("locked.txt", 4)));

        Assert.True(result.Failures.Count == 1, "目标被占用必须记为失败");
        Assert.Contains(result.AffectedFiles!,
            w => w.Path == Path.Combine(_remoteRoot, "locked.txt") + SyncExecutor.TmpSuffix && !w.ExpectsExist);
    }

    /// <summary>v1.7.6 收尾（落位预检）：目标被占用时，在历史存档之前就失败——
    /// 每轮重试都不再白存一份相同旧版（真实 exe 烟测实锤：2Hz 风暴期间 3 秒白存 8 份归档）。</summary>
    [Fact]
    public void 目标被占用_历史存档之前就失败_零归档()
    {
        File.WriteAllText(LocalPath("busy.txt"), "new");
        File.WriteAllText(RemotePath("busy.txt"), "old");
        var histDir = TempDir("hist");
        var history = new DataSys.Core.History.HistoryStore(histDir, "t", 10, TimeSpan.FromDays(90));
        using var lockStream = new FileStream(RemotePath("busy.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var result = SyncExecutor.Execute(
                [new ActionItem(ActionKind.CopyToRemote, "busy.txt", Entry("busy.txt", 4))],
                _localRoot, _remoteRoot, _store,
                new DataSys.Core.SyncPassOptions { History = history });

            Assert.True(result.Failures.Count == 1, "目标被占用必须记为失败");
            Assert.Contains("占用", result.Failures[0].Reason);
            Assert.Equal("old", File.ReadAllText(RemotePath("busy.txt")));
            Assert.Empty(Directory.Exists(histDir)
                ? Directory.GetFiles(histDir, "*", SearchOption.AllDirectories)
                : []);
            Assert.False(_store.LoadBaseline().ContainsKey("busy.txt"));
        }
        finally
        {
            lockStream.Dispose();
            try { Directory.Delete(histDir, true); } catch { }
        }
    }

    /// <summary>并行段的小文件复制失败，同样要携带 tmp 回声记录（并行体内追加需加锁）。</summary>
    [Fact]
    public void 并行段复制失败_同样携带tmp回声()
    {
        File.WriteAllText(LocalPath("ok.txt"), "fine");
        File.WriteAllText(LocalPath("bad.txt"), "nope");
        File.WriteAllText(RemotePath("bad.txt"), "old");
        using var lockStream = new FileStream(RemotePath("bad.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
        SyncExecutor.ParallelCopyDegreeOverride = 4;
        try
        {
            var result = Execute(
                new ActionItem(ActionKind.CopyToRemote, "ok.txt", Entry("ok.txt", 4)),
                new ActionItem(ActionKind.CopyToRemote, "bad.txt", Entry("bad.txt", 4)));

            Assert.Equal(1, result.Copied);
            Assert.Single(result.Failures, f => f.Action.RelPath == "bad.txt");
            Assert.Contains(result.AffectedFiles!,
                w => w.Path == Path.Combine(_remoteRoot, "bad.txt") + SyncExecutor.TmpSuffix && !w.ExpectsExist);
        }
        finally
        {
            SyncExecutor.ParallelCopyDegreeOverride = null;
            lockStream.Dispose();
        }
    }

    /// <summary>v1.7.6：复制成功时，回声清单的落位元数据必须取自复制前后取样核实的源端状态
    /// （旧实现落位后对源文件二次 stat，元数据口径与实际拷出的内容脱节）。</summary>
    [Fact]
    public void 复制成功_回声清单元数据与源端取样一致()
    {
        var mtime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("meta.txt"), "12345");
        File.SetLastWriteTimeUtc(LocalPath("meta.txt"), mtime);

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "meta.txt", Entry("meta.txt", 5, mtime)));

        var affected = result.AffectedFiles!.Single(w => w.Path == Path.Combine(_remoteRoot, "meta.txt"));
        Assert.Equal(5, affected.Size);
        Assert.Equal(mtime, affected.MtimeUtc);
    }

    /// <summary>v1.7.4：复制顶替同名目录时，整棵旧目录树的文件必须逐个存入历史库——
    /// 旧实现 Directory.Delete(recursive) 整树删除绕过历史库，目录里的内容全部丢失。</summary>
    [Fact]
    public void 复制顶替同名目录_目录树文件逐个存档历史()
    {
        var histDir = TempDir("history");
        var history = new DataSys.Core.History.HistoryStore(histDir, "t", 10, TimeSpan.FromDays(90));
        File.WriteAllText(LocalPath("x"), "file");
        Directory.CreateDirectory(RemotePath("x/sub"));
        File.WriteAllText(RemotePath("x/sub/inner.txt"), "inner");
        File.WriteAllText(RemotePath("x/top.txt"), "top");

        var result = SyncExecutor.Execute(
            [new ActionItem(ActionKind.CopyToRemote, "x", Entry("x", 4))],
            _localRoot, _remoteRoot, _store,
            new DataSys.Core.SyncPassOptions { History = history });

        Assert.Equal(1, result.Copied);
        Assert.Equal("file", File.ReadAllText(RemotePath("x")));   // x 现在是文件
        var archived = Directory.GetFiles(histDir, "*", SearchOption.AllDirectories);
        Assert.Contains(archived, f => Path.GetFileName(f).StartsWith("inner.") && Path.GetFileName(f).EndsWith(".txt"));
        Assert.Contains(archived, f => Path.GetFileName(f).StartsWith("top.") && Path.GetFileName(f).EndsWith(".txt"));
    }

    /// <summary>v1.7.4：类型冲突的配对删除不得误删本轮刚复制过去的文件——
    /// 旧执行顺序（复制段在前、删除段在后）会把刚写入的文件当成「待删除的旧目录」删掉，
    /// 同步内容当轮在对端消失、下一轮对账才补回。</summary>
    [Fact]
    public void 类型冲突_复制顶替后同轮跳过冗余删除()
    {
        File.WriteAllText(LocalPath("x"), "file");
        Directory.CreateDirectory(RemotePath("x/sub"));
        File.WriteAllText(RemotePath("x/sub/inner.txt"), "inner");

        // 比对器对类型冲突产出「删除 + 复制」配对（目录让位），这里按同一顺序交给执行器
        var result = Execute(
            new ActionItem(ActionKind.DeleteRemote, "x"),
            new ActionItem(ActionKind.CopyToRemote, "x", Entry("x", 4)));

        Assert.Equal(1, result.Copied);
        Assert.Equal(0, result.Deleted);   // 冗余删除被跳过
        Assert.Equal("file", File.ReadAllText(RemotePath("x")));   // 刚同步的文件仍在
        Assert.True(_store.LoadBaseline().ContainsKey("x"));
    }

    /// <summary>v1.7.4：单个大文件的复制中途必须可取消（旧实现整个 Copy 循环没有检查点，
    /// 停止/编辑任务要等大文件传完才能返回，Stop 的 Join 10 秒超时后旧通道在后台继续跑）。</summary>
    [Fact]
    public async Task 大文件复制中途取消_秒级返回_不留临时文件()
    {
        var src = LocalPath("big.bin");
        var bytes = new byte[32 * 1024 * 1024];
        new Random(9).NextBytes(bytes);
        File.WriteAllBytes(src, bytes);

        using var cts = new CancellationTokenSource();
        var tmp = RemotePath("big.bin") + SyncExecutor.TmpSuffix;
        var caught = (Exception?)null;
        var sw = Stopwatch.StartNew();
        var task = Task.Run(() =>
        {
            try
            {
                SyncExecutor.Execute(
                    [new ActionItem(ActionKind.CopyToRemote, "big.bin", Entry("big.bin", bytes.Length))],
                    _localRoot, _remoteRoot, _store,
                    new DataSys.Core.SyncPassOptions
                    {
                        VerifyAfterCopy = false,
                        SpeedLimitBytesPerSecond = 4L << 20,   // 4MB/s：32MB ≈ 8 秒，保证取消落在复制中途
                        Cancel = cts.Token,
                    });
            }
            catch (Exception ex) { caught = ex; }
        });

        var deadline = Stopwatch.StartNew();
        while (!File.Exists(tmp) && deadline.ElapsedMilliseconds < 8000)
            await Task.Delay(20);
        Assert.True(File.Exists(tmp), "复制应已开始（tmp 已落盘）");
        cts.Cancel();
        task.Wait(15000);
        sw.Stop();

        Assert.IsType<OperationCanceledException>(caught);
        Assert.True(sw.Elapsed.TotalSeconds < 8, $"取消后应秒级返回，实际 {sw.Elapsed.TotalSeconds:F1}s（含 8 秒限速全程则说明检查点未生效）");
        Assert.False(File.Exists(tmp), "取消后不得留下临时文件");
    }

    [Fact]
    public void 目标路径存在同名目录_复制前先清除目录树()
    {
        File.WriteAllText(LocalPath("x"), "file");
        Directory.CreateDirectory(RemotePath("x/sub"));
        File.WriteAllText(RemotePath("x/sub/inner.txt"), "inner");

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "x", Entry("x", 4)));

        Assert.Equal(1, result.Copied);
        Assert.Equal("file", File.ReadAllText(RemotePath("x")));   // x 现在是文件
    }

    [Fact]
    public void 基线只为成功动作更新()
    {
        var lockedSrc = LocalPath("locked.txt");
        File.WriteAllText(lockedSrc, "data");
        File.WriteAllText(LocalPath("ok.txt"), "fine");
        using var lockStream = new FileStream(lockedSrc, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Execute(
            new ActionItem(ActionKind.CopyToRemote, "locked.txt", Entry("locked.txt", 4)),
            new ActionItem(ActionKind.CopyToRemote, "ok.txt", Entry("ok.txt", 4)));

        var baseline = _store.LoadBaseline();
        Assert.False(baseline.ContainsKey("locked.txt"));
        Assert.True(baseline.ContainsKey("ok.txt"));
        Assert.Single(result.Failures);
        Assert.Equal(1, result.Copied);
    }

    [Fact]
    public void 目录删除排在文件删除之后执行()
    {
        Directory.CreateDirectory(RemotePath("sub"));
        File.WriteAllText(RemotePath("sub/a.txt"), "a");

        var result = Execute(
            new ActionItem(ActionKind.DeleteRemote, "sub"),        // 故意把目录删除排在前面
            new ActionItem(ActionKind.DeleteRemote, "sub/a.txt"));

        Assert.Equal(2, result.Deleted);
        Assert.False(Directory.Exists(RemotePath("sub")));
    }

    [Fact]
    public void 删除动作统一排后_交错输入时复制仍先执行()
    {
        // 锁定删除分流的行为语义：分流实现改为 O(N) 时不得改变执行顺序
        File.WriteAllText(LocalPath("keep.txt"), "k");
        File.WriteAllText(RemotePath("gone1.txt"), "1");
        File.WriteAllText(RemotePath("gone2.txt"), "2");

        var result = Execute(
            new ActionItem(ActionKind.DeleteRemote, "gone1.txt"),
            new ActionItem(ActionKind.CopyToRemote, "keep.txt", Entry("keep.txt")),
            new ActionItem(ActionKind.DeleteRemote, "gone2.txt"));

        var logText = string.Join("|", result.LogEntries);
        Assert.True(
            logText.IndexOf("复制 本地→远程 keep.txt", StringComparison.Ordinal)
            < logText.IndexOf("删除 本地→远程 gone1.txt", StringComparison.Ordinal),
            $"交错输入时复制应先于删除执行，实际日志顺序：{logText}");
        Assert.Equal(1, result.Copied);
        Assert.Equal(2, result.Deleted);
    }

    [Fact]
    public void 大批量删除动作_线性时间完成()
    {
        // 旧实现 nonDeletes = actions.Where(a => !deletes.Contains(a)) 为 O(N×D)：
        // 5 万条删除 ≈ 25 亿次记录比较，整树删除直接卡死（v1.5.0 评估 P0-2a）
        var actions = Enumerable.Range(0, 50_000)
            .Select(i => new ActionItem(ActionKind.DeleteLocal, $"dir{i}/f.txt"))
            .ToArray();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = Execute(actions);
        sw.Stop();

        Assert.Equal(50_000, result.Deleted);   // 目标不存在按幂等成功计
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10),
            $"5 万条删除应线性时间完成，实际 {sw.Elapsed.TotalSeconds:F1}s");
    }

    // ---------- 冲突日志明确化：胜出方/理由/副本去向/两端一致 ----------

    [Fact]
    public void MarkSynced_作为首个动作_不产生空日志异常()
    {
        // 回归：MarkSynced 不写日志，若它是首个动作，Execute 末尾 log[^1] 会对空列表抛索引异常并无限重试
        var result = Execute(new ActionItem(ActionKind.MarkSynced, "a.txt", Entry("a.txt")));

        Assert.Empty(result.Failures);
        Assert.Contains("已一致 a.txt", result.LogEntries.Last());
        Assert.True(_store.LoadBaseline().ContainsKey("a.txt"));
    }

    // ---------- v1.6.0：日志去术语（用户可见日志不得出现引擎术语/英文枚举） ----------

    [Fact]
    public void 失败日志_中文动作与方向_不含英文枚举()
    {
        // 旧实现：失败 [CopyToRemote] ghost.txt：... —— 英文枚举直接暴露在用户日志框
        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "ghost.txt", Entry("ghost.txt")));

        var line = Assert.Single(result.LogEntries, l => l.Contains("ghost.txt"));
        Assert.Contains("复制", line);
        Assert.Contains("本地→远程", line);
        Assert.DoesNotContain("CopyToRemote", line);
        Assert.StartsWith("失败", line);
    }

    [Fact]
    public void 删除失败日志_同样去枚举()
    {
        // 只读目录里制造删除失败较繁琐，直接用不存在的删除目标验证成功路径措辞之外，
        // 用被占用文件验证失败措辞：独占本地文件 → 删除失败
        var src = LocalPath("locked-del.txt");
        File.WriteAllText(src, "x");
        using var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Execute(new ActionItem(ActionKind.DeleteLocal, "locked-del.txt"));

        var line = Assert.Single(result.LogEntries, l => l.Contains("失败"));
        Assert.Contains("删除", line);
        Assert.DoesNotContain("DeleteLocal", line);
    }

    [Fact]
    public void 一致日志_不含基线术语()
    {
        var result = Execute(new ActionItem(ActionKind.MarkSynced, "a.txt", Entry("a.txt")));

        Assert.DoesNotContain("基线", result.LogEntries.Last());
    }

    [Fact]
    public void 动作记录_复制成功_含时间方向大小()
    {
        var mtime = new DateTime(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("a.txt"), "hello");
        File.SetLastWriteTimeUtc(LocalPath("a.txt"), mtime);

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "a.txt", Entry("a.txt", 5, mtime)));

        var a = Assert.Single(result.Actions);
        Assert.Equal("复制", a.Kind);
        Assert.Equal("本地→远程", a.Direction);
        Assert.Equal("a.txt", a.RelPath);
        Assert.Equal(5, a.Bytes);
        Assert.True(a.Success);
        Assert.Null(a.Detail);
        Assert.Equal("复制到远程", a.Summary);   // 用户可读描述
    }

    [Fact]
    public void 动作记录_失败动作含原因_标记未成功()
    {
        // 源文件不存在 → 复制失败
        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "ghost.txt", Entry("ghost.txt", 3)));

        var failed = Assert.Single(result.Actions);
        Assert.False(failed.Success);
        Assert.Equal("ghost.txt", failed.RelPath);
        Assert.NotNull(failed.Detail);
    }

    [Fact]
    public void 冲突裁决_产出结构化记录_日志仅一行摘要()
    {
        var winner = new DateTime(2026, 11, 17, 10, 0, 0, DateTimeKind.Utc);
        var loser = new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("doc.txt"), "local-new");
        File.SetLastWriteTimeUtc(LocalPath("doc.txt"), winner);
        File.WriteAllText(RemotePath("doc.txt"), "remote-old");
        File.SetLastWriteTimeUtc(RemotePath("doc.txt"), loser);

        var result = Execute(new ActionItem(ActionKind.ConflictLocalWins, "doc.txt", Entry("doc.txt", 9, winner)));

        Assert.Equal(1, result.Conflicts);
        var c = Assert.Single(result.ConflictDetails);
        Assert.Equal("doc.txt", c.RelPath);
        Assert.Equal("两端各自修改过", c.Reason);
        Assert.Equal("本地", c.WinnerSide);
        Assert.Equal(winner, c.WinnerTimeUtc);
        Assert.Equal("远程", c.LoserSide);
        Assert.NotNull(c.ConflictCopy);
        Assert.StartsWith("doc.conflict-", c.ConflictCopy);
        Assert.True(c.Synced);

        var line = result.LogEntries.Last();   // 日志里只留一行摘要，详情进冲突表
        Assert.StartsWith("冲突 doc.txt：", line);
        Assert.Contains("已保留本地的版本", line);
        Assert.Contains("doc.conflict-", line);
        Assert.Equal("local-new", File.ReadAllText(RemotePath("doc.txt")));   // 胜方内容已落位远程
        Assert.Contains("remote-old", Directory.GetFiles(_remoteRoot, "*", SearchOption.TopDirectoryOnly)
            .Select(File.ReadAllText));                                       // 败方旧版存为副本
    }

    [Fact]
    public void 冲突日志_远程胜出_写明方向()
    {
        var winner = new DateTime(2026, 11, 17, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(LocalPath("doc.txt"), "local-old");
        File.SetLastWriteTimeUtc(LocalPath("doc.txt"), new DateTime(2026, 11, 15, 8, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(RemotePath("doc.txt"), "remote-new");
        File.SetLastWriteTimeUtc(RemotePath("doc.txt"), winner);

        var result = Execute(new ActionItem(ActionKind.ConflictRemoteWins, "doc.txt", Entry("doc.txt", 10, winner)));

        var c = Assert.Single(result.ConflictDetails);
        Assert.Equal("远程", c.WinnerSide);
        Assert.Equal("本地", c.LoserSide);
        Assert.NotNull(c.ConflictCopy);
        Assert.StartsWith("doc.conflict-", c.ConflictCopy);

        var line = result.LogEntries.Last();
        Assert.StartsWith("冲突 doc.txt：", line);
        Assert.Contains("已保留远程的版本", line);
        Assert.Equal("remote-new", File.ReadAllText(LocalPath("doc.txt")));
    }

    // ---------- 失败原因（v1.7.2：结果明细「失败原因」列曾直接显示英文原始异常） ----------

    public static TheoryData<Exception, string> SystemFailures => new()
    {
        { new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020)),
            "文件正被其他程序占用，暂时无法读写" },
        { new UnauthorizedAccessException("Access to the path is denied."),
            "没有访问权限（文件可能是只读，或需要更高权限）" },
        { new PathTooLongException("The path is too long."),
            "路径太长，超出了系统允许的长度" },
        { new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)),
            "磁盘空间已满" },
        { new DirectoryNotFoundException("Could not find a part of the path 'Z:\\missing'."),
            "文件或文件夹不存在（可能已被移动或删除，或网络盘、移动盘未连接）" },
        { new IOException("The directory is not empty."),
            "读写文件时出错（The directory is not empty.）" },

        // 系统异常的英文消息里嵌着文件路径：路径含中文时也必须翻译（本产品的用户同步的就是中文文件名）
        { new IOException("The process cannot access the file 'D:\\同步盘\\季度报告（最终版）.docx' because it is being used by another process.",
            unchecked((int)0x80070020)), "文件正被其他程序占用，暂时无法读写" },
        { new UnauthorizedAccessException("Access to the path 'C:\\机密资料\\a.txt' is denied."), "没有访问权限（文件可能是只读，或需要更高权限）" },
        { new DirectoryNotFoundException("Could not find a part of the path 'E:\\已断开的移动盘\\子目录\\a.txt'."),
            "文件或文件夹不存在（可能已被移动或删除，或网络盘、移动盘未连接）" },

        // 网络盘 / 移动盘常见错误
        { new IOException("The network path was not found.", unchecked((int)0x80070035)), "网络路径不可用（网络盘或共享文件夹无法访问）" },
        { new IOException("The specified network name is no longer available.", unchecked((int)0x80070040)), "网络连接已中断（网络盘连接被断开）" },
        // 现场（v1.7.4）：映射盘上单个目录读失败报的就是这一条（Win32 错误 59）
        { new IOException("Unexpected network error.", unchecked((int)0x8007003B)), "出现了意外的网络错误（网络盘或共享文件夹的连接不稳定）" },
        { new IOException("The device is not ready.", unchecked((int)0x80070015)), "设备未就绪（移动盘或网络盘没有连接）" },
        { new IOException("The drive cannot find the drive requested.", unchecked((int)0x80070013)), "盘符无效（移动盘或网络盘已断开）" },
        { new IOException("The file or directory is corrupted and unreadable.", unchecked((int)0x80070570)), "文件或目录已损坏，无法读取" },

        // 引擎自己抛出的中文说明：按类型本会被翻译，但必须原样保留
        { new DirectoryNotFoundException("目录不存在或暂不可达：D:\\TestSrc"), "目录不存在或暂不可达：D:\\TestSrc" },
    };

    [Theory]
    [MemberData(nameof(SystemFailures))]
    public void 失败原因_系统常见错误_翻译成直白中文(Exception ex, string expected)
        => Assert.Equal(expected, SyncExecutor.DescribeFailure(ex));

    [Fact]
    public void 失败原因_程序自身的中文说明与无法识别的错误_原样保留()
    {
        Assert.Equal("复制校验失败：目标哈希 abc ≠ 源哈希 def",
            SyncExecutor.DescribeFailure(new IOException("复制校验失败：目标哈希 abc ≠ 源哈希 def")));
        Assert.Equal("boom", SyncExecutor.DescribeFailure(new InvalidOperationException("boom")));
    }

    [Fact]
    public void 源文件被占用_失败原因_动作明细_日志行都用直白中文()
    {
        var src = LocalPath("locked.txt");
        File.WriteAllText(src, "data");
        using var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);   // 独占

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "locked.txt", Entry("locked.txt", 4)));

        Assert.Contains("正被其他程序占用", Assert.Single(result.Failures).Reason);
        Assert.Contains("正被其他程序占用", Assert.Single(result.Actions).Detail);
        Assert.Contains("正被其他程序占用", Assert.Single(result.LogEntries));
    }

    [Fact]
    public void 冲突处理时被替换的文件被占用_失败原因用直白中文()
    {
        File.WriteAllText(LocalPath("doc.txt"), "local-new");
        File.WriteAllText(RemotePath("doc.txt"), "remote-old");
        using var lockStream = new FileStream(RemotePath("doc.txt"), FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Execute(new ActionItem(ActionKind.ConflictLocalWins, "doc.txt", Entry("doc.txt", 9)));

        Assert.Contains("正被其他程序占用", Assert.Single(result.Failures).Reason);
    }

    [Fact]
    public void 通道级失败原因_带上消息里的路径_让人知道是哪个目录读不了()
    {
        // 文件级失败有「失败文件」列，不需要路径；通道级错误只在详情头部显示一行，必须带上出问题的路径
        var ex = new UnauthorizedAccessException("Access to the path 'C:\\System Volume Information' is denied.");

        Assert.Equal("没有访问权限（文件可能是只读，或需要更高权限）：C:\\System Volume Information",
            SyncExecutor.DescribeFailure(ex, includePath: true));
        Assert.Equal("没有访问权限（文件可能是只读，或需要更高权限）",
            SyncExecutor.DescribeFailure(ex));   // 默认不带路径
    }

    [Fact]
    public void 文件名是中文且被占用_失败原因仍是中文()
    {
        var src = LocalPath("季度报告（最终版）.docx");
        File.WriteAllText(src, "data");
        using var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);   // 独占

        var result = Execute(new ActionItem(ActionKind.CopyToRemote, "季度报告（最终版）.docx", Entry("季度报告（最终版）.docx", 4)));

        Assert.Equal("文件正被其他程序占用，暂时无法读写", Assert.Single(result.Failures).Reason);
    }

    [Fact]
    public void 删除被占用文件_失败原因用直白中文()
    {
        var target = RemotePath("locked-del.txt");
        File.WriteAllText(target, "data");
        using var lockStream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Execute(new ActionItem(ActionKind.DeleteRemote, "locked-del.txt", Entry("locked-del.txt", 4)));

        Assert.Contains("正被其他程序占用", Assert.Single(result.Failures).Reason);
    }
}
