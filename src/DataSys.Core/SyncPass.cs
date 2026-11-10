using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Core;

/// <summary>
/// 一次同步通道：扫描两端 → 三方比对 → 执行动作 → 基线清理。
/// 根目录不可达时抛 DirectoryNotFoundException，由上层（任务通道）退避重试。
/// </summary>
public static class SyncPass
{
    public static SyncPassResult Run(SyncMode mode, string localRoot, string remoteRoot,
        IStateStore store, ExcludeMatcher filter)
    {
        var local = TreeScanner.Scan(localRoot, filter);
        var remote = TreeScanner.Scan(remoteRoot, filter);

        // 先清理基线遗留，再比对：单向模式下目标端被删的条目当轮移除，
        // 比对时源端即为「新建」，同轮完成复活（真镜像），无需等下一轮。
        CleanupBaseline(mode, store, local.Keys, remote.Keys);

        var actions = SyncDiffer.Diff(mode, store.LoadBaseline(), local, remote);
        return SyncExecutor.Execute(actions, localRoot, remoteRoot, store);
    }

    /// <summary>
    /// 清理基线遗留，保证比对稳定收敛：
    /// - 双向：两端当前都不存在的条目（如两端都删）移除；
    /// - 单向：目标端缺失的条目移除——比对时源端条目变「新建」，目标被删文件从源端复活（真镜像）。
    /// </summary>
    private static void CleanupBaseline(SyncMode mode, IStateStore store,
        IReadOnlyCollection<string> local, IReadOnlyCollection<string> remote)
    {
        var localSet = new HashSet<string>(local, StringComparer.OrdinalIgnoreCase);
        var remoteSet = new HashSet<string>(remote, StringComparer.OrdinalIgnoreCase);

        var stale = store.LoadBaseline()
            .Where(kv => mode switch
            {
                SyncMode.Bidirectional => !localSet.Contains(kv.Key) && !remoteSet.Contains(kv.Key),
                SyncMode.ToLocal => !localSet.Contains(kv.Key),      // 目标=本地
                SyncMode.ToRemote => !remoteSet.Contains(kv.Key),    // 目标=远程
                _ => false,
            })
            .Select(kv => kv.Key)
            .ToList();

        if (stale.Count > 0)
            store.Remove(stale);
    }
}
