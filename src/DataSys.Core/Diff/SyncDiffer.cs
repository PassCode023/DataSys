using DataSys.Core.Model;

namespace DataSys.Core.Diff;

/// <summary>
/// 三方比对：基线（上次同步成功时的约定状态） vs 本地 vs 远程 → 动作清单。
///
/// 判等口径：size 相同且 mtimeUtc 差 ≤ 2 秒（兼容 FAT/网盘精度）。目录只看存在性，时间戳不参与。
/// 双向冲突：新者胜（时间相同本地胜）；一边删除一边修改：改动胜过删除。
/// 单向：源端权威；目标自建文件保留；源端删除→目标删除（目标已改则保留）；覆盖目标自有版本前先存冲突副本。
/// </summary>
public static class SyncDiffer
{
    private static readonly TimeSpan MtimeTolerance = TimeSpan.FromSeconds(2);

    private enum State { Missing, Unchanged, Changed, New }

    public static List<ActionItem> Diff(SyncMode mode,
        IReadOnlyDictionary<string, FileEntry> baseline,
        IReadOnlyDictionary<string, FileEntry> local,
        IReadOnlyDictionary<string, FileEntry> remote)
    {
        var actions = new List<ActionItem>();

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in baseline.Keys.Concat(local.Keys).Concat(remote.Keys))
            paths.Add(key);

        foreach (var path in paths)
        {
            baseline.TryGetValue(path, out var b);
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);

            switch (mode)
            {
                case SyncMode.Bidirectional:
                    DiffBidirectional(path, b, l, r, actions);
                    break;
                case SyncMode.ToLocal:
                    DiffOneWay(path, b, source: r, target: l, copyToTarget: ActionKind.CopyToLocal,
                        deleteTarget: ActionKind.DeleteLocal, conflictSourceWins: ActionKind.ConflictRemoteWins, actions);
                    break;
                case SyncMode.ToRemote:
                    DiffOneWay(path, b, source: l, target: r, copyToTarget: ActionKind.CopyToRemote,
                        deleteTarget: ActionKind.DeleteRemote, conflictSourceWins: ActionKind.ConflictLocalWins, actions);
                    break;
            }
        }
        return actions;
    }

    // ---------- 双向 ----------

    private static void DiffBidirectional(string path, FileEntry? b, FileEntry? l, FileEntry? r, List<ActionItem> actions)
    {
        // 类型冲突：一侧文件、另一侧同名目录 → 目录让位（删目录 + 复制文件）
        if (l is not null && r is not null && l.IsDir != r.IsDir)
        {
            if (l.IsDir)
            {
                actions.Add(new(ActionKind.DeleteLocal, path));
                actions.Add(new(ActionKind.CopyToLocal, path, r));
            }
            else
            {
                actions.Add(new(ActionKind.DeleteRemote, path));
                actions.Add(new(ActionKind.CopyToRemote, path, l));
            }
            return;
        }

        var ls = StateOf(l, b);
        var rs = StateOf(r, b);

        switch (ls, rs)
        {
            case (State.New, State.Missing):
                actions.Add(new(ActionKind.CopyToRemote, path, l));
                break;
            case (State.Missing, State.New):
                actions.Add(new(ActionKind.CopyToLocal, path, r));
                break;

            case (State.Changed, State.Unchanged):
            case (State.Changed, State.Missing):
                actions.Add(new(ActionKind.CopyToRemote, path, l));
                break;
            case (State.Unchanged, State.Changed):
            case (State.Missing, State.Changed):
                actions.Add(new(ActionKind.CopyToLocal, path, r));
                break;

            case (State.Missing, State.Unchanged):
                actions.Add(new(ActionKind.DeleteRemote, path));
                break;
            case (State.Unchanged, State.Missing):
                actions.Add(new(ActionKind.DeleteLocal, path));
                break;

            case (State.New, State.New):
            case (State.Changed, State.Changed):
                // 双边独立新建/都改过：新者胜，败方存冲突副本。时间相同本地胜。
                bool localWins = l!.MtimeUtc >= r!.MtimeUtc;
                actions.Add(new(localWins ? ActionKind.ConflictLocalWins : ActionKind.ConflictRemoteWins,
                    path, localWins ? l : r));
                break;

            // (Unchanged, Unchanged) / (Missing, Missing) / (New, Unchanged) 等组合：无动作
        }
    }

    // ---------- 单向（source = 权威端） ----------

    private static void DiffOneWay(string path, FileEntry? b, FileEntry? source, FileEntry? target,
        ActionKind copyToTarget, ActionKind deleteTarget, ActionKind conflictSourceWins, List<ActionItem> actions)
    {
        // 类型冲突：源端权威，目标侧让位
        if (source is not null && target is not null && source.IsDir != target.IsDir)
        {
            actions.Add(new(deleteTarget, path));
            actions.Add(new(copyToTarget, path, source));
            return;
        }

        var ss = StateOf(source, b);
        var ts = StateOf(target, b);

        switch (ss)
        {
            case State.New:
            case State.Changed:
                // 目标自建/自改过 → 覆盖前先存冲突副本防丢；否则直接复制
                actions.Add(new(ts is State.New or State.Changed
                    ? conflictSourceWins
                    : copyToTarget, path, source));
                break;

            case State.Unchanged:
                break;   // 源端未动：目标自由（本地变动不影响远程端 / 反之）

            case State.Missing when b is not null && ts == State.Unchanged:
                actions.Add(new(deleteTarget, path));   // 源端删除 → 目标删除
                break;

            case State.Missing when b is not null && ts == State.Changed:
                break;   // 源端删除但目标已改：改动胜过删除，保留目标

            // State.Missing 且基线无（目标自建）或目标也缺：无动作
        }
    }

    // ---------- 状态推导 ----------

    private static State StateOf(FileEntry? current, FileEntry? baselineEntry)
    {
        if (current is null)
            return State.Missing;
        if (baselineEntry is null)
            return State.New;
        if (current.IsDir)   // 目录只看存在性：两侧都在即未变
            return State.Unchanged;
        return IsSame(current, baselineEntry) ? State.Unchanged : State.Changed;
    }

    private static bool IsSame(FileEntry a, FileEntry b)
        => a.Size == b.Size
           && (Math.Abs((a.MtimeUtc - b.MtimeUtc).Ticks) <= MtimeTolerance.Ticks
               || (a.Hash is not null && b.Hash is not null && a.Hash == b.Hash));   // 时间戳碰了但哈希一致 → 未变
}
