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
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // rename 预配对：一侧路径消失 + 新路径出现且元数据吻合，且对端源路径未动、目标路径空闲
        // → 对端执行移动（同卷瞬时，不重传内容）。仅文件；目录改名由子文件配对 + 空目录删/建兜底。
        switch (mode)
        {
            case SyncMode.Bidirectional:
                DetectRenames(baseline, renamedSide: local, otherSide: remote, ActionKind.RenameRemote, actions, consumed);
                DetectRenames(baseline, renamedSide: remote, otherSide: local, ActionKind.RenameLocal, actions, consumed);
                break;
            case SyncMode.ToLocal:
                DetectRenames(baseline, renamedSide: remote, otherSide: local, ActionKind.RenameLocal, actions, consumed);
                break;   // 目标端（本地）擅自改名不配对：镜像语义由复活兜底
            case SyncMode.ToRemote:
                DetectRenames(baseline, renamedSide: local, otherSide: remote, ActionKind.RenameRemote, actions, consumed);
                break;
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in baseline.Keys.Concat(local.Keys).Concat(remote.Keys))
            paths.Add(key);
        paths.ExceptWith(consumed);

        foreach (var path in paths)
            DiffOnePath(mode, path, baseline, local, remote, actions);
        return actions;
    }

    /// <summary>
    /// 定点比对（v1.7.6 定点重试用）：只对给定路径跑逐路径状态机，语义与全量 <see cref="Diff"/> 完全一致。
    /// 故意不做 rename 预配对：配对需要整树快照（一侧消失 + 另一侧新出现的全局视角），子集上会把
    /// 两个互不相关的失败路径误配成一次改名。改名失败的重试由调用方回退全量通道。
    /// </summary>
    public static List<ActionItem> DiffPaths(SyncMode mode,
        IReadOnlyDictionary<string, FileEntry> baseline,
        IReadOnlyDictionary<string, FileEntry> local,
        IReadOnlyDictionary<string, FileEntry> remote,
        IEnumerable<string> paths)
    {
        var actions = new List<ActionItem>();
        foreach (var path in paths)
            DiffOnePath(mode, path, baseline, local, remote, actions);
        return actions;
    }

    private static void DiffOnePath(SyncMode mode, string path,
        IReadOnlyDictionary<string, FileEntry> baseline,
        IReadOnlyDictionary<string, FileEntry> local,
        IReadOnlyDictionary<string, FileEntry> remote,
        List<ActionItem> actions)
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

    /// <summary>
    /// 在 renamedSide 上推断 rename 对（一对一贪心，按路径序保证确定性），
    /// 成立条件：旧路径在基线且已消失、新路径不在基线、size+mtime 吻合（双方哈希齐则需相等）、
    /// 对端旧路径未改动、对端新路径空闲。命中则产出对端移动动作并消耗两个路径。
    /// 候选按 size 分桶检索：整目录改名（数万文件）时不得按 D×C 逐一遍历（会假死）。
    /// </summary>
    private static void DetectRenames(IReadOnlyDictionary<string, FileEntry> baseline,
        IReadOnlyDictionary<string, FileEntry> renamedSide, IReadOnlyDictionary<string, FileEntry> otherSide,
        ActionKind renameOnOtherSide, List<ActionItem> actions, ISet<string> consumed)
    {
        var deletedPaths = baseline.Keys
            .Where(p => !baseline[p].IsDir && !renamedSide.ContainsKey(p) && !consumed.Contains(p))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var createdEntries = renamedSide.Values
            .Where(e => !e.IsDir && !baseline.ContainsKey(e.RelPath) && !consumed.Contains(e.RelPath))
            .OrderBy(e => e.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 按 size 建桶（保持路径序）：匹配检索从 O(C) 降到 O(桶大小)，总体近线性
        var createdBysize = new Dictionary<long, List<FileEntry>>();
        foreach (var entry in createdEntries)
        {
            if (!createdBysize.TryGetValue(entry.Size, out var bucket))
                createdBysize[entry.Size] = bucket = [];
            bucket.Add(entry);
        }

        foreach (var oldPath in deletedPaths)
        {
            var oldEntry = baseline[oldPath];
            if (!createdBysize.TryGetValue(oldEntry.Size, out var candidates))
                continue;

            FileEntry? match = null;
            foreach (var q in candidates)
            {
                if (consumed.Contains(q.RelPath) || !IsRenameMatch(oldEntry, q))
                    continue;
                if (!otherSide.TryGetValue(oldPath, out var otherOld) || !IsSame(otherOld, oldEntry))
                    break;   // 对端旧路径被动过/缺失：该旧路径无任何配对可能（条件与候选无关）
                if (!otherSide.ContainsKey(q.RelPath))
                {
                    match = q;
                    break;
                }
            }
            if (match is null)
                continue;

            actions.Add(new ActionItem(renameOnOtherSide, oldPath, match, ToPath: match.RelPath));
            consumed.Add(oldPath);
            consumed.Add(match.RelPath);
        }
    }

    /// <summary>rename 身份判据：size 相同 + mtime 容差内（双方哈希齐则须相等）。纯元数据，不读文件。</summary>
    private static bool IsRenameMatch(FileEntry old, FileEntry created)
        => old.Size == created.Size
           && Math.Abs((old.MtimeUtc - created.MtimeUtc).Ticks) <= MtimeTolerance.Ticks
           && (old.Hash is null || created.Hash is null || old.Hash == created.Hash);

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

            case (State.New, State.New) when IsSame(l!, r!):
            case (State.Changed, State.Changed) when IsSame(l!, r!):
                // 两端已一致（独立同改/首同步已存在相同文件）→ 不冲突，仅补记基线
                actions.Add(new(ActionKind.MarkSynced, path, l));
                break;

            case (State.New, State.New):
            case (State.Changed, State.Changed):
                if (l!.IsDir && r!.IsDir)
                {
                    // 两侧同名目录并存：目录只看存在性，不算冲突（避免递归删除整棵目录树的数据丢失）；
                    // 目录内文件按各自路径逐一比对
                    actions.Add(new(ActionKind.MarkSynced, path, l));
                    break;
                }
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
                if (source!.IsDir && target is not null && target.IsDir)
                {
                    // 两侧同名目录并存：目录只看存在性，不算冲突，目标目录树原样保留
                    actions.Add(new(ActionKind.MarkSynced, path, source));
                    break;
                }
                if (target is not null && IsSame(source!, target))
                {
                    // 两端内容一致（首次同步已存在相同文件/基线丢失后重启）：只补记基线，
                    // 不复制不冲突——否则丢一次基线就会把目标端整树另存冲突副本再重拷
                    actions.Add(new(ActionKind.MarkSynced, path, source));
                    break;
                }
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
