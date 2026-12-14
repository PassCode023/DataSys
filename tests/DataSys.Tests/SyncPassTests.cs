using DataSys.Core;
using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;
using Exec = DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>同步通道集成：扫描 + 三方比对 + 执行 + 基线清理，真实目录与 SQLite 状态库。</summary>
public class SyncPassTests : IDisposable
{
    private readonly string _local = TempDir("local");
    private readonly string _remote = TempDir("remote");
    private readonly string _db = TempFile("state.db");
    private readonly SqliteStateStore _store;

    public SyncPassTests()
    {
        Directory.CreateDirectory(_local);
        Directory.CreateDirectory(_remote);
        _store = new SqliteStateStore(_db);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-pass-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-pass-{Guid.NewGuid():N}-{name}");

    private string L(string rel) => Path.Combine(_local, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_remote, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>v1.7.4：文件与同名文件夹冲突的整通道语义——目录树逐文件进历史库、
    /// 冗余删除被跳过、当轮对端落位为文件；下一轮不得再有任何动作。</summary>
    [Fact]
    public void 类型冲突_文件顶替同名文件夹_历史完整且当轮落位()
    {
        File.WriteAllText(L("foo"), "local-file-content");
        Directory.CreateDirectory(R("foo/sub"));
        File.WriteAllText(R("foo/a.txt"), "remote-a");
        File.WriteAllText(R("foo/sub/b.txt"), "remote-b");
        var histDir = TempDir("history");
        using var store = new SqliteStateStore(_db);
        var history = new DataSys.Core.History.HistoryStore(histDir, "t", 10, TimeSpan.FromDays(90));

        var pass1 = SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None,
            new DataSys.Core.SyncPassOptions { History = history });

        Assert.Equal(1, pass1.Copied);
        Assert.Equal(0, pass1.Deleted);
        Assert.Equal("local-file-content", File.ReadAllText(R("foo")));   // 当轮落位为文件
        var archived = Directory.GetFiles(histDir, "*", SearchOption.AllDirectories);
        Assert.Contains(archived, f => Path.GetFileName(f).StartsWith("a."));
        Assert.Contains(archived, f => Path.GetFileName(f).StartsWith("b."));   // 子目录里的文件也在历史库

        var pass2 = SyncPass.Run(SyncMode.ToRemote, _local, _remote, store, ExcludeMatcher.None,
            new DataSys.Core.SyncPassOptions { History = history });
        Assert.Equal(0, pass2.Copied + pass2.Deleted + pass2.Renamed);   // 已一致，零动作
    }

    private SyncPassResult Pass(SyncMode mode)
        => SyncPass.Run(mode, _local, _remote, _store, ExcludeMatcher.None);

    [Fact]
    public void 扫描阶段上报已扫描条目数_结果携带扫描总数()
    {
        File.WriteAllText(L("a.txt"), "a");
        Directory.CreateDirectory(L("sub"));
        File.WriteAllText(L("sub/b.txt"), "b");
        File.WriteAllText(R("c.txt"), "c");

        var events = new List<Exec.SyncPassProgress>();
        var result = SyncPass.Run(SyncMode.Bidirectional, _local, _remote, _store, ExcludeMatcher.None,
            new SyncPassOptions { Progress = new InlineCollector(events) });

        // 本地 3 条目（a.txt + sub + sub/b.txt）+ 远程 1 条目（c.txt）
        Assert.Equal(4, result.ScannedEntries);
        var scanEvents = events.Where(e => e.Phase == Exec.SyncProgressPhase.Scan && e.ScannedItems >= 0).ToList();
        Assert.NotEmpty(scanEvents);
        Assert.Equal(4, scanEvents.Max(e => e.ScannedItems));   // 计数递增到扫描总数
        Assert.Contains(events, e => e.Phase == Exec.SyncProgressPhase.Diff);   // 比对阶段照常上报
    }

    /// <summary>测试内联收集器（回调同步执行，无跨线程时序问题）。</summary>
    private sealed class InlineCollector(List<Exec.SyncPassProgress> sink) : IProgress<Exec.SyncPassProgress>
    {
        public void Report(Exec.SyncPassProgress value) => sink.Add(value);
    }

    [Fact]
    public void 双向首同步_两侧异构树互相落位_第二轮无动作()
    {
        Directory.CreateDirectory(L("docs"));
        File.WriteAllText(L("docs/a.md"), "local-doc");
        Directory.CreateDirectory(R("pics"));
        File.WriteAllText(R("pics/b.png"), "remote-pic");

        var first = Pass(SyncMode.Bidirectional);

        Assert.Equal(2, first.Copied);
        Assert.Equal("local-doc", File.ReadAllText(R("docs/a.md")));
        Assert.Equal("remote-pic", File.ReadAllText(L("pics/b.png")));

        var second = Pass(SyncMode.Bidirectional);
        Assert.Equal(0, second.Copied + second.Deleted + second.Conflicts);
        Assert.Empty(second.Failures);
        Assert.Empty(second.ScanErrors);   // 正常同步不产生扫描错误
    }

    [Fact]
    public void 双向首同步_同名不同内容_新者胜并留冲突副本()
    {
        var newer = new DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("shared.txt"), "local-ver");
        File.SetLastWriteTimeUtc(L("shared.txt"), newer);
        File.WriteAllText(R("shared.txt"), "remote-ver");
        File.SetLastWriteTimeUtc(R("shared.txt"), newer.AddHours(-2));

        var first = Pass(SyncMode.Bidirectional);

        Assert.Equal(1, first.Conflicts);
        Assert.Equal("local-ver", File.ReadAllText(R("shared.txt")));
        Assert.Single(Directory.GetFiles(_remote, "shared.conflict-*.txt"));
        Assert.Equal(0, Pass(SyncMode.Bidirectional).Conflicts);   // 收敛
    }

    /// <summary>v1.7.6（P1 哈希读不了按未知保护）：哈希裁决读不到文件（被占用等）时本轮不动该路径，
    /// 不按元数据口径硬判「已修改」——旧实现会把占用当成修改去复制（复制又失败进重试风暴），
    /// 两端都被碰过时还会生成无谓的冲突副本。</summary>
    [Fact]
    public void 哈希裁决读不了文件_本轮按未知保护_无动作无失败()
    {
        var t0 = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("doc.txt"), "same-content");
        File.SetLastWriteTimeUtc(L("doc.txt"), t0);
        Pass(SyncMode.ToRemote);   // 首轮复制：基线带哈希

        File.WriteAllText(L("doc.txt"), "XXXX-content");   // 同长度（12 字节）假变更
        File.SetLastWriteTimeUtc(L("doc.txt"), t0.AddHours(1));
        using var lockStream = new FileStream(L("doc.txt"), FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Pass(SyncMode.Bidirectional);

        Assert.Equal(0, result.Copied + result.Deleted + result.Conflicts + result.Renamed);
        Assert.Empty(result.Failures);                                       // 不按元数据口径去复制占用文件
        Assert.Equal("same-content", File.ReadAllText(R("doc.txt")));        // 未知内容不外传
        Assert.Equal(1, result.UnknownFileCount);                            // 跳过计数上行（文件日志记录）
        Assert.Contains(result.LogEntries, l => l.Contains("读不了") && l.Contains("doc.txt"));
    }

    /// <summary>v1.7.6（P2 假变更写回进回声清单）：哈希裁决发现「内容没变、只是时间戳被碰」后
    /// 把基线时间戳写回磁盘自愈——写回触发的事件必须在回声清单里（路径 + 写回后的期望元数据），
    /// 否则每次写回都被当成真实改动，多跑一轮全量。</summary>
    [Fact]
    public void 假变更时间戳写回_纳入回声清单且当轮不再重拷()
    {
        var t0 = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("doc.txt"), "content");
        File.SetLastWriteTimeUtc(L("doc.txt"), t0);
        Pass(SyncMode.ToRemote);   // 首轮复制：基线带哈希 + t0

        File.SetLastWriteTimeUtc(L("doc.txt"), t0.AddMinutes(5));   // 假变更：内容没变，只碰了时间戳
        var result = Pass(SyncMode.Bidirectional);

        Assert.Equal(0, result.Copied);   // 哈希一致 → 写回时间戳自愈，不重拷
        Assert.Equal(t0, File.GetLastWriteTimeUtc(L("doc.txt")));
        var write = result.AffectedFiles!.Single(w => w.Path == L("doc.txt"));
        Assert.Equal(7, write.Size);
        Assert.Equal(t0, write.MtimeUtc);   // 回声清单按写回后的期望状态登记
    }

    /// <summary>v1.7.6（P1 首次同步内容比对）：两端同尺寸、时间戳超出容差、基线没有哈希的候选文件，
    /// 判冲突前先读内容比对——相同只补记基线（带哈希），不再产生「内容完全相同」的冲突副本。
    /// 不是「强制全量校验」：只有准备判冲突/覆盖的候选才读，工作量与冲突候选数成正比。</summary>
    [Fact]
    public void 首次同步_两端同内容不同时间戳_只补记基线不产生冲突副本()
    {
        var data = new string('x', 4096);
        File.WriteAllText(L("drift.bin"), data);
        File.WriteAllText(R("drift.bin"), data);
        File.SetLastWriteTimeUtc(L("drift.bin"), new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(R("drift.bin"), new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc));

        var result = Pass(SyncMode.Bidirectional);

        Assert.Equal(0, result.Conflicts);
        Assert.Equal(0, result.Copied);
        Assert.Empty(Directory.GetFiles(_remote, "drift.conflict-*"));
        var baseline = _store.LoadBaseline();
        Assert.NotNull(baseline.TryGetValue("drift.bin", out var e) ? e.Hash : null);   // 比对过的内容记入基线
    }

    [Fact]
    public void 首次同步单向_源目标同内容不同时间戳_不另存冲突副本()
    {
        var data = "identical-bytes";
        File.WriteAllText(L("f.bin"), data);
        File.WriteAllText(R("f.bin"), data);
        File.SetLastWriteTimeUtc(L("f.bin"), new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(R("f.bin"), new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc));

        var result = Pass(SyncMode.ToRemote);

        Assert.Equal(0, result.Conflicts);
        Assert.Equal(0, result.Copied);
        Assert.Empty(Directory.GetFiles(_remote, "f.conflict-*"));
    }

    [Fact]
    public void 首次同步_两端同尺寸不同内容_仍按冲突处理()
    {
        File.WriteAllText(L("same.bin"), new string('a', 1024));
        File.WriteAllText(R("same.bin"), new string('b', 1024));
        File.SetLastWriteTimeUtc(L("same.bin"), new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(R("same.bin"), new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc));

        var result = Pass(SyncMode.Bidirectional);

        Assert.Equal(1, result.Conflicts);
        Assert.Single(Directory.GetFiles(_remote, "same.conflict-*.bin"));
    }

    [Fact]
    public void 双向_本地删远程改_文件以远程修改版复活()
    {
        File.WriteAllText(L("f.txt"), "v1");
        File.WriteAllText(R("f.txt"), "v1");
        Pass(SyncMode.Bidirectional);

        File.Delete(L("f.txt"));
        File.WriteAllText(R("f.txt"), "v2-remote-edit");

        var pass = Pass(SyncMode.Bidirectional);

        Assert.Equal("v2-remote-edit", File.ReadAllText(L("f.txt")));   // 改动胜过删除
        var next = Pass(SyncMode.Bidirectional);
        Assert.Equal(0, next.Copied + next.Deleted);
    }

    [Fact]
    public void 本地同步_远程删除传播本地_本地自建文件保留()
    {
        File.WriteAllText(R("from-remote.txt"), "x");
        File.WriteAllText(L("mine-only.txt"), "keep-me");
        Pass(SyncMode.ToLocal);   // from-remote.txt 落到本地

        Assert.True(File.Exists(L("from-remote.txt")));

        File.Delete(R("from-remote.txt"));

        var pass = Pass(SyncMode.ToLocal);

        Assert.False(File.Exists(L("from-remote.txt")));   // 源端删除 → 目标删除
        Assert.True(File.Exists(L("mine-only.txt")));      // 目标自建 → 保留
    }

    [Fact]
    public void 远程同步_本地删除传播远程_远程自建保留()
    {
        File.WriteAllText(L("from-local.txt"), "x");
        File.WriteAllText(R("theirs-only.txt"), "keep");
        Pass(SyncMode.ToRemote);

        File.Delete(L("from-local.txt"));

        Pass(SyncMode.ToRemote);

        Assert.False(File.Exists(R("from-local.txt")));
        Assert.True(File.Exists(R("theirs-only.txt")));
    }

    [Fact]
    public void 双端都删_基线遗留条目被清理()
    {
        File.WriteAllText(L("both.txt"), "x");
        File.WriteAllText(R("both.txt"), "x");
        Pass(SyncMode.Bidirectional);
        Assert.True(_store.LoadBaseline().ContainsKey("both.txt"));

        File.Delete(L("both.txt"));
        File.Delete(R("both.txt"));

        Pass(SyncMode.Bidirectional);

        Assert.DoesNotContain("both.txt", _store.LoadBaseline().Keys);
    }

    [Fact]
    public void 本地新建空目录_同步到远程()
    {
        Directory.CreateDirectory(L("empty-dir"));

        Pass(SyncMode.Bidirectional);

        Assert.True(Directory.Exists(R("empty-dir")));
        Assert.Equal(0, Pass(SyncMode.Bidirectional).Copied);
    }

    [Fact]
    public void 本地同步_本地删掉已同步文件_下一轮从远程复活()
    {
        File.WriteAllText(R("mirror.txt"), "content");
        Pass(SyncMode.ToLocal);
        Assert.True(File.Exists(L("mirror.txt")));

        File.Delete(L("mirror.txt"));   // 目标端删除 = 本地变动，不应影响远程
        Pass(SyncMode.ToLocal);

        Assert.True(File.Exists(L("mirror.txt")));          // 镜像语义：从源端复活
        Assert.Equal("content", File.ReadAllText(L("mirror.txt")));
        Assert.True(File.Exists(R("mirror.txt")));          // 远程原封不动
    }

    [Fact]
    public void 一端根目录不可达_抛DirectoryNotFoundException供上层退避重试()
    {
        Directory.Delete(_remote, true);

        Assert.Throws<DirectoryNotFoundException>(() => Pass(SyncMode.Bidirectional));
    }

    /// <summary>写文件，连同父目录一起建。</summary>
    private void PutL(string rel, string content) => Put(L(rel), content);

    private void PutR(string rel, string content) => Put(R(rel), content);

    private static void Put(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // ---------- 扫描错误隔离（v1.7.5）：读不出来的目录，其下路径本轮「不拷、不删、基线不动」 ----------
    // 现场（v1.7.4）：映射盘上一个目录报「意外的网络错误」，整轮作废、从头重扫，一个文件都同步不了。
    // 现在扫描器跳过读不出来的目录；但快照里缺了一棵子树，比对器会当成「这一端已删除」并向对端传播——
    // 单向模式下目标端的文件被源端「删除」带走，双向模式下两端互相删。通道必须把这些路径整段保护起来。

    /// <summary>现场场景（ToRemote）：远程端一个目录读不出来，其余新文件照常同步；该目录下一个字节不动——
    /// 哪怕是首次同步、两端内容不同：看不到目标现状就不能覆盖（正常流程要先给目标自改的版本存冲突副本）。</summary>
    [Fact]
    public void 远程同步_远程目录读不出来_其余文件照常同步_该目录下不动_恢复后按冲突规则处理()
    {
        PutL("new/a.jpg", "local-new");
        PutL("locked/v.txt", "local-ver");
        Directory.CreateDirectory(R("locked"));
        PutR("locked/v.txt", "remote-edited");

        using (AclDeny.List(R("locked")))
        {
            var pass = Pass(SyncMode.ToRemote);

            Assert.Equal(1, pass.Copied);
            Assert.True(File.Exists(R("new/a.jpg")));       // 其余文件照常同步
            Assert.Empty(pass.Failures);                     // 受保护路径根本不产生动作，不是「动作失败」
            var error = Assert.Single(pass.ScanErrors);
            Assert.Equal("locked", error.RelPath);
            Assert.False(error.OnLocalSide);
            Assert.Contains(R("locked"), error.Reason);      // 原因里带完整路径：用户得知道是哪个目录
        }

        Assert.Equal("remote-edited", File.ReadAllText(R("locked/v.txt")));   // 目标自改的版本没被覆盖
        Assert.Empty(Directory.GetFiles(R("locked"), "*.conflict-*"));

        // 目录恢复可读后下一轮照常处理：目标自改过 → 先存冲突副本再覆盖
        Pass(SyncMode.ToRemote);

        Assert.Equal("local-ver", File.ReadAllText(R("locked/v.txt")));
        var conflictCopy = Assert.Single(Directory.GetFiles(R("locked"), "*.conflict-*"));
        Assert.Equal("remote-edited", File.ReadAllText(conflictCopy));
    }

    /// <summary>双向：本地目录读不出来，快照里缺了它——不能被当成「本地已删除」去删远程副本。</summary>
    [Fact]
    public void 双向同步_本地目录读不出来_不把本地文件当成已删除去删远程_其余照常()
    {
        PutL("vault/a.txt", "v1");
        PutL("keep.txt", "v1");
        PutR("vault/a.txt", "v1");
        PutR("keep.txt", "v1");
        Pass(SyncMode.Bidirectional);

        PutL("keep.txt", "v2-local-edit");
        using (AclDeny.List(L("vault")))
        {
            var pass = Pass(SyncMode.Bidirectional);

            Assert.Equal(1, pass.Copied);
            Assert.Equal(0, pass.Deleted);
            Assert.Equal("v2-local-edit", File.ReadAllText(R("keep.txt")));   // 其余文件照常同步
            var error = Assert.Single(pass.ScanErrors);
            Assert.Equal("vault", error.RelPath);
            Assert.True(error.OnLocalSide);
        }

        Assert.Equal("v1", File.ReadAllText(R("vault/a.txt")));   // 远程副本没被「本地已删除」带走
    }

    /// <summary>单向：源端目录读不出来 → 源端「看不见」≠ 源端已删除，目标副本不能删。</summary>
    [Fact]
    public void 远程同步_本地源目录读不出来_不把远程副本当成该删()
    {
        PutL("vault/a.txt", "v1");
        PutR("vault/a.txt", "v1");
        Pass(SyncMode.ToRemote);

        using (AclDeny.List(L("vault")))
        {
            var pass = Pass(SyncMode.ToRemote);

            Assert.Equal(0, pass.Copied + pass.Deleted + pass.Renamed);
            Assert.True(Assert.Single(pass.ScanErrors).OnLocalSide);
        }

        Assert.Equal("v1", File.ReadAllText(R("vault/a.txt")));
    }

    [Fact]
    public void 本地同步_远程源目录读不出来_不把本地副本当成该删()
    {
        PutL("vault/a.txt", "v1");
        PutR("vault/a.txt", "v1");
        Pass(SyncMode.ToLocal);

        using (AclDeny.List(R("vault")))
        {
            var pass = Pass(SyncMode.ToLocal);

            Assert.Equal(0, pass.Copied + pass.Deleted + pass.Renamed);
            Assert.False(Assert.Single(pass.ScanErrors).OnLocalSide);
        }

        Assert.Equal("v1", File.ReadAllText(L("vault/a.txt")));
    }

    /// <summary>目标端目录读不出来：其下基线条目在快照里「缺失」，不能被当成遗留清掉——
    /// 基线丢了，目录恢复后两端本已一致的文件会被当成目标自建，白存一份冲突副本再重拷。</summary>
    [Theory]
    [InlineData(SyncMode.ToRemote)]
    [InlineData(SyncMode.ToLocal)]
    public void 目标端目录读不出来_其下基线条目保留_不当成遗留清掉(SyncMode mode)
    {
        PutL("vault/a.txt", "v1");
        PutR("vault/a.txt", "v1");
        Pass(mode);
        Assert.True(_store.LoadBaseline().ContainsKey("vault/a.txt"));
        var target = mode == SyncMode.ToRemote ? R("vault") : L("vault");

        using (AclDeny.List(target))
            Assert.Single(Pass(mode).ScanErrors);

        Assert.True(_store.LoadBaseline().ContainsKey("vault/a.txt"));
    }

    /// <summary>改名配对的判据是「旧路径消失 + 新路径出现且大小时间吻合」：目录读不出来造成的「消失」不能触发改名，
    /// 否则对端的文件被凭空挪走。</summary>
    [Fact]
    public void 双向同步_本地目录读不出来_其下文件不参与改名配对()
    {
        var t = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        PutL("old/a.txt", "same-size");
        File.SetLastWriteTimeUtc(L("old/a.txt"), t);
        PutR("old/a.txt", "same-size");
        File.SetLastWriteTimeUtc(R("old/a.txt"), t);
        Pass(SyncMode.Bidirectional);

        // 假象：「本地把 old/a.txt 改名成了 new/a.txt」——old 读不出来（像被删了），
        // new 处恰好有个大小、时间都一样的新文件
        PutL("new/a.txt", "same-size");
        File.SetLastWriteTimeUtc(L("new/a.txt"), t);

        using (AclDeny.List(L("old")))
        {
            var pass = Pass(SyncMode.Bidirectional);

            Assert.Equal(0, pass.Renamed + pass.Deleted + pass.Copied);
        }

        Assert.Equal("same-size", File.ReadAllText(R("old/a.txt")));   // 远程的文件没被改名带走
    }

    /// <summary>未知子树的路径判定：目录本身与所有后代命中；同前缀的兄弟目录、上级目录不命中。</summary>
    [Fact]
    public void 未知子树判定_目录本身与后代命中_同前缀的兄弟目录不命中()
    {
        var scope = new UnreadableScope(["vault", "202506/28/15-19993"]);

        Assert.True(scope.Covers("vault"));
        Assert.True(scope.Covers("vault/a.txt"));
        Assert.True(scope.Covers("vault/deep/deeper/a.txt"));
        Assert.True(scope.Covers("VAULT/A.TXT"));                                 // 路径比较不分大小写（与快照字典同口径）
        Assert.True(scope.Covers("202506/28/15-19993/IMG_0001.JPG"));
        Assert.False(scope.Covers("vault2/a.txt"));                               // 同前缀的兄弟目录不是后代
        Assert.False(scope.Covers("202506/28/15-1999/a.txt"));
        Assert.False(scope.Covers("202506/28"));                                  // 上级目录不在未知子树里
        Assert.False(scope.Covers("a.txt"));
        Assert.False(new UnreadableScope([]).Covers("a.txt"));                    // 没有读不出来的目录：一律不命中
    }

    // ---------- 增量复查（v1.7.5）：重试只探测读不出来的目录是否恢复，不再整树重扫 ----------

    [Fact]
    public void 复查_目录仍读不出来_原路径原侧别_原因更新为本次探测结果()
    {
        PutR("locked/v.txt", "x");
        using var deny = AclDeny.List(R("locked"));

        var still = SyncPass.ProbeUnreadable(_local, _remote,
            [new ScanError("locked", OnLocalSide: false, Reason: "旧原因")], CancellationToken.None);

        var only = Assert.Single(still);
        Assert.Equal("locked", only.RelPath);
        Assert.False(only.OnLocalSide);
        Assert.NotEqual("旧原因", only.Reason);          // 原因是本次探测到的，不是上一轮的旧话
        Assert.Contains("没有访问权限", only.Reason);
    }

    [Fact]
    public void 复查_目录恢复可读或已被删除_返回空_交给全量通道处理()
    {
        PutR("back/v.txt", "x");                          // 已恢复可读
        PutL("gone/a.txt", "x");
        File.Delete(L("gone/a.txt"));
        Directory.Delete(L("gone"));                      // 读不出来期间被用户删掉了

        var still = SyncPass.ProbeUnreadable(_local, _remote,
            [new ScanError("back", OnLocalSide: false, Reason: "旧"),
             new ScanError("gone", OnLocalSide: true, Reason: "旧")], CancellationToken.None);

        Assert.Empty(still);   // 两种情况都交给全量通道：恢复的补同步，删除的按语义传播
    }

    [Fact]
    public void 复查_取消令牌生效()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            SyncPass.ProbeUnreadable(_local, _remote, [new ScanError("x", false, "r")], cts.Token));
    }
}
