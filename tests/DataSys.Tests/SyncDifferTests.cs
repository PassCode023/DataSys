using DataSys.Core.Diff;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>三方比对（基线 vs 本地 vs 远程）→ 动作清单。全部用内存快照，纯逻辑测试。</summary>
public class SyncDifferTests
{
    private static readonly DateTime T0 = new(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);

    private static FileEntry F(string path, long size = 1, DateTime? mtime = null, bool isDir = false)
        => new(path, size, mtime ?? T0.AddHours(size), isDir);

    private static Dictionary<string, FileEntry> D(params FileEntry[] entries)
        => new(entries.Select(e => KeyValuePair.Create(e.RelPath, e)), StringComparer.OrdinalIgnoreCase);

    private static List<ActionItem> Diff(SyncMode mode,
        IReadOnlyDictionary<string, FileEntry> baseline,
        IReadOnlyDictionary<string, FileEntry> local,
        IReadOnlyDictionary<string, FileEntry> remote)
        => SyncDiffer.Diff(mode, baseline, local, remote);

    // ---------- 双向：单边变动 ----------

    [Fact]
    public void 双向_本地新建文件_复制到远程()
    {
        var actions = Diff(SyncMode.Bidirectional, D(), D(F("a.txt", 10)), D());

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.CopyToRemote, action.Kind);
        Assert.Equal("a.txt", action.RelPath);
        Assert.Equal(F("a.txt", 10), action.Source);
    }

    [Fact]
    public void 双向_远程新建文件_复制到本地()
    {
        var actions = Diff(SyncMode.Bidirectional, D(), D(), D(F("a.txt", 10)));

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.CopyToLocal, action.Kind);
    }

    [Fact]
    public void 双向_本地修改远程未动_复制到远程()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 2));
        var r = D(F("a.txt", 1));

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.CopyToRemote, action.Kind);
    }

    [Fact]
    public void 双向_远程修改本地未动_复制到本地()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 1));
        var r = D(F("a.txt", 9));

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.CopyToLocal, action.Kind);
    }

    [Fact]
    public void 双向_时间戳两秒以内视为未修改()
    {
        var b = D(F("a.txt", 5, T0));
        var l = D(F("a.txt", 5, T0.AddSeconds(1.5)));   // 容差内
        var r = D(F("a.txt", 5, T0));

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        Assert.Empty(actions);
    }

    // ---------- 双向：删除传播 ----------

    [Fact]
    public void 双向_本地删除远程未动_删除远程()
    {
        var b = D(F("a.txt"));
        var r = D(F("a.txt"));

        var actions = Diff(SyncMode.Bidirectional, b, D(), r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.DeleteRemote, action.Kind);
        Assert.Null(action.Source);
    }

    [Fact]
    public void 双向_远程删除本地未动_删除本地()
    {
        var b = D(F("a.txt"));
        var l = D(F("a.txt"));

        var actions = Diff(SyncMode.Bidirectional, b, l, D());

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.DeleteLocal, action.Kind);
    }

    [Fact]
    public void 双向_两端都删_无动作()
    {
        var b = D(F("a.txt"));

        Assert.Empty(Diff(SyncMode.Bidirectional, b, D(), D()));
    }

    [Fact]
    public void 双向_本地删除远程已修改_改动胜过删除_复制到本地()
    {
        var b = D(F("a.txt", 1));
        var r = D(F("a.txt", 2));

        var actions = Diff(SyncMode.Bidirectional, b, D(), r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.CopyToLocal, action.Kind);
    }

    // ---------- 双向：冲突 ----------

    [Fact]
    public void 双向_两端都改_新者胜_本地新_冲突本地胜()
    {
        var b = D(F("a.txt", 1, T0));
        var l = D(F("a.txt", 2, T0.AddHours(5)));   // 本地新
        var r = D(F("a.txt", 3, T0.AddHours(3)));

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.ConflictLocalWins, action.Kind);
        Assert.Equal(2, action.Source!.Size);       // 胜方条目随动作下发
    }

    [Fact]
    public void 双向_两端都改_远程新_冲突远程胜()
    {
        var b = D(F("a.txt", 1, T0));
        var l = D(F("a.txt", 2, T0.AddHours(3)));
        var r = D(F("a.txt", 3, T0.AddHours(5)));   // 远程新

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.ConflictRemoteWins, action.Kind);
    }

    [Fact]
    public void 双向_两端都改_时间相同_本地胜()
    {
        var b = D(F("a.txt", 1, T0));
        var l = D(F("a.txt", 2, T0.AddHours(5)));
        var r = D(F("a.txt", 3, T0.AddHours(5)));

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        Assert.Equal(ActionKind.ConflictLocalWins, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 双向_两端独立新建同名_按冲突处理()
    {
        var l = D(F("a.txt", 2, T0.AddHours(5)));   // 本地新
        var r = D(F("a.txt", 3, T0.AddHours(3)));

        var actions = Diff(SyncMode.Bidirectional, D(), l, r);

        Assert.Equal(ActionKind.ConflictLocalWins, Assert.Single(actions).Kind);
    }

    // ---------- 双向：目录与类型冲突 ----------

    [Fact]
    public void 双向_本地新建空目录_目录复制到远程()
    {
        var l = D(F("newdir", isDir: true));

        var actions = Diff(SyncMode.Bidirectional, D(), l, D());

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.CopyToRemote, action.Kind);
        Assert.True(action.Source!.IsDir);
    }

    [Fact]
    public void 双向_本地文件与远程同名目录冲突_目录让位()
    {
        var l = D(F("x", 5, T0, isDir: false));
        var r = D(F("x", 0, T0, isDir: true));

        var actions = Diff(SyncMode.Bidirectional, D(), l, r);

        Assert.Equal(ActionKind.DeleteRemote, actions[0].Kind);
        Assert.Equal(ActionKind.CopyToRemote, actions[1].Kind);
    }

    [Fact]
    public void 双向_本地目录与远程同名文件冲突_目录让位()
    {
        var l = D(F("x", 0, T0, isDir: true));
        var r = D(F("x", 5, T0, isDir: false));

        var actions = Diff(SyncMode.Bidirectional, D(), l, r);

        Assert.Equal(ActionKind.DeleteLocal, actions[0].Kind);
        Assert.Equal(ActionKind.CopyToLocal, actions[1].Kind);
    }

    [Fact]
    public void 双向_目录因子文件增减导致时间戳变化_不产生目录动作()
    {
        var b = D(F("sub", isDir: true), F("sub/a.txt", 1));
        var l = D(F("sub", 0, T0.AddHours(9), isDir: true), F("sub/a.txt", 1));
        var r = D(F("sub", isDir: true), F("sub/a.txt", 1));

        var actions = Diff(SyncMode.Bidirectional, b, l, r);

        Assert.Empty(actions);    // 目录时间戳不参与比对
    }

    // ---------- 单向：ToLocal（远程=源，本地=目标） ----------

    [Fact]
    public void 本地同步_远程新建_复制到本地()
    {
        var r = D(F("a.txt", 10));

        var actions = Diff(SyncMode.ToLocal, D(), D(), r);

        Assert.Equal(ActionKind.CopyToLocal, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 本地同步_远程修改_覆盖本地()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 1));
        var r = D(F("a.txt", 2));

        var actions = Diff(SyncMode.ToLocal, b, l, r);

        Assert.Equal(ActionKind.CopyToLocal, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 本地同步_远程未动_本地自改不影响远程_无动作()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 77));   // 本地改了
        var r = D(F("a.txt", 1));    // 远程没动

        var actions = Diff(SyncMode.ToLocal, b, l, r);

        Assert.Empty(actions);
    }

    [Fact]
    public void 本地同步_远程删除且本地未动_删除本地()
    {
        var b = D(F("a.txt"));
        var l = D(F("a.txt"));

        var actions = Diff(SyncMode.ToLocal, b, l, D());

        Assert.Equal(ActionKind.DeleteLocal, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 本地同步_远程删除但本地已改_改动胜过删除_保留本地()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 2));   // 本地改过

        var actions = Diff(SyncMode.ToLocal, b, l, D());

        Assert.Empty(actions);
    }

    [Fact]
    public void 本地同步_本地自建文件_远程从未有过_保留不动()
    {
        var l = D(F("mine.txt", 5));

        var actions = Diff(SyncMode.ToLocal, D(), l, D());

        Assert.Empty(actions);
    }

    [Fact]
    public void 本地同步_远程改了本地也改过_源端权威但先存冲突副本()
    {
        var b = D(F("a.txt", 1, T0));
        var l = D(F("a.txt", 2, T0.AddHours(5)));   // 本地改过（更新）
        var r = D(F("a.txt", 3, T0.AddHours(3)));   // 远程也改了（较旧）

        var actions = Diff(SyncMode.ToLocal, b, l, r);

        // 单向模式源端是权威：即使本地更新也以远程为准，但本地版本先存为冲突副本
        Assert.Equal(ActionKind.ConflictRemoteWins, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 本地同步_远程新建且本地恰好自建同名_冲突副本保护本地版本()
    {
        var l = D(F("a.txt", 2));
        var r = D(F("a.txt", 3));

        var actions = Diff(SyncMode.ToLocal, D(), l, r);

        Assert.Equal(ActionKind.ConflictRemoteWins, Assert.Single(actions).Kind);
    }

    // ---------- 单向：ToRemote（本地=源，远程=目标）对称抽查 ----------

    [Fact]
    public void 远程同步_本地修改_复制到远程()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 2));
        var r = D(F("a.txt", 1));

        var actions = Diff(SyncMode.ToRemote, b, l, r);

        Assert.Equal(ActionKind.CopyToRemote, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 远程同步_远程自建文件_本地从未有过_保留不动()
    {
        var r = D(F("theirs.txt", 5));

        var actions = Diff(SyncMode.ToRemote, D(), D(), r);

        Assert.Empty(actions);
    }

    [Fact]
    public void 远程同步_本地删除且远程未动_删除远程()
    {
        var b = D(F("a.txt"));
        var r = D(F("a.txt"));

        var actions = Diff(SyncMode.ToRemote, b, D(), r);

        Assert.Equal(ActionKind.DeleteRemote, Assert.Single(actions).Kind);
    }

    [Fact]
    public void 远程同步_远程未动_远程自改不影响本地_无动作()
    {
        var b = D(F("a.txt", 1));
        var l = D(F("a.txt", 1));
        var r = D(F("a.txt", 88));

        var actions = Diff(SyncMode.ToRemote, b, l, r);

        Assert.Empty(actions);
    }

    // ---------- 两侧同名目录并存：目录只看存在性，不算冲突（防递归删除数据丢失） ----------

    [Fact]
    public void 双向_两侧各自新建同名目录_并存不算冲突()
    {
        var l = D(F("资料", isDir: true, mtime: T0.AddHours(1)));
        var r = D(F("资料", isDir: true, mtime: T0.AddHours(5)));

        var actions = Diff(SyncMode.Bidirectional, D(), l, r);

        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.MarkSynced, action.Kind);   // 两侧都在=已同步；子文件按各自路径比对
    }

    [Fact]
    public void 双向_两侧各自新建同名目录_目录内文件按各自路径比对不删除()
    {
        var l = D(F("资料", isDir: true, mtime: T0.AddHours(1)), F("资料/本地独有.txt", 2));
        var r = D(F("资料", isDir: true, mtime: T0.AddHours(5)), F("资料/远程独有.txt", 3));

        var actions = Diff(SyncMode.Bidirectional, D(), l, r);

        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.DeleteLocal or ActionKind.DeleteRemote);
        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.ConflictLocalWins or ActionKind.ConflictRemoteWins);
        Assert.Contains(actions, a => a.Kind == ActionKind.CopyToRemote && a.RelPath == "资料/本地独有.txt");
        Assert.Contains(actions, a => a.Kind == ActionKind.CopyToLocal && a.RelPath == "资料/远程独有.txt");
    }

    [Fact]
    public void 单向_两侧各自新建同名目录_不算冲突且目标自建内容保留()
    {
        var l = D(F("相册", isDir: true, mtime: T0.AddHours(1)), F("相册/源文件.txt", 2));
        var r = D(F("相册", isDir: true, mtime: T0.AddHours(5)), F("相册/目标自建.txt", 3));

        var actions = Diff(SyncMode.ToRemote, D(), l, r);

        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.ConflictLocalWins or ActionKind.ConflictRemoteWins);
        Assert.DoesNotContain(actions, a => a.Kind is ActionKind.DeleteRemote);
        Assert.Contains(actions, a => a.Kind == ActionKind.MarkSynced && a.RelPath == "相册");
        Assert.Contains(actions, a => a.Kind == ActionKind.CopyToRemote && a.RelPath == "相册/源文件.txt");
        Assert.DoesNotContain(actions, a => a.RelPath == "相册/目标自建.txt");   // 目标自建：无动作=保留
    }

    // ---------- 单向：两端相同内容（v1.7.0 P0：丢基线时不再整树冲突副本） ----------

    [Fact]
    public void 单向_两端相同内容_仅补记基线不复制不冲突()
    {
        // 基线为空（首次同步/基线丢失），但两端文件完全一致 → 不是冲突，补记基线即可
        foreach (var mode in new[] { SyncMode.ToRemote, SyncMode.ToLocal })
        {
            var actions = Diff(mode, D(), D(F("a.txt", 10)), D(F("a.txt", 10)));
            var action = Assert.Single(actions);
            Assert.Equal(ActionKind.MarkSynced, action.Kind);
            Assert.Equal("a.txt", action.RelPath);
        }
    }

    [Fact]
    public void 单向_两端相同内容但为目录_仍补记基线()
    {
        var actions = Diff(SyncMode.ToRemote, D(), D(F("sub", 0, isDir: true)), D(F("sub", 0, isDir: true)));
        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.MarkSynced, action.Kind);
    }

    [Fact]
    public void 单向_两端不同内容_仍按冲突处理()
    {
        var actions = Diff(SyncMode.ToRemote, D(), D(F("a.txt", 10)), D(F("a.txt", 12)));
        var action = Assert.Single(actions);
        Assert.Equal(ActionKind.ConflictLocalWins, action.Kind);
    }

    [Fact]
    public void 单向_目标自建_源端缺失_保留不动()
    {
        // 基线为空 + 源端没有 + 目标端有 → 目标自建，必须保留（真镜像语义的边界）
        Assert.Empty(Diff(SyncMode.ToRemote, D(), D(), D(F("a.txt", 10))));
    }

    [Fact]
    public void 单向_源端有目标无_仍复制()
    {
        var action = Assert.Single(Diff(SyncMode.ToRemote, D(), D(F("a.txt", 10)), D()));
        Assert.Equal(ActionKind.CopyToRemote, action.Kind);
    }
}
