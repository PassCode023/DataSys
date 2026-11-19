using DataSys.Core.Diff;
using DataSys.Core.Exec;
using DataSys.Core.Hashing;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Core;

/// <summary>单次通道的可选行为。</summary>
public sealed record SyncPassOptions
{
    /// <summary>复制完成后回读目标校验哈希（防传输损坏）。默认开。</summary>
    public bool VerifyAfterCopy { get; init; } = true;

    /// <summary>历史版本库（覆盖/删除前存版）。null = 不存历史。</summary>
    public History.HistoryStore? History { get; init; }

    /// <summary>进度事件接收器（扫描/比对/执行逐动作上报）。null = 不上报。</summary>
    public IProgress<Exec.SyncPassProgress>? Progress { get; init; }

    /// <summary>同步限速（字节/秒）。null 或 ≤0 = 不限速。</summary>
    public long? SpeedLimitBytesPerSecond { get; init; }

    /// <summary>限速器实例（Execute 内部创建，跨文件共享配额）。</summary>
    public Exec.BandwidthPacer? Pacer { get; init; }

    /// <summary>取消令牌：任务停止/重载时中止进行中的通道（扫描/比对/执行逐段检查点）。</summary>
    public CancellationToken Cancel { get; init; }
}

/// <summary>
/// 一次同步通道：扫描两端 → 按需哈希裁决 → 基线清理 → 三方比对 → 执行动作。
/// 根目录不可达时抛 DirectoryNotFoundException，由上层（任务通道）退避重试。
/// </summary>
public static class SyncPass
{
    private static readonly TimeSpan MtimeTolerance = TimeSpan.FromSeconds(2);

    public static SyncPassResult Run(SyncMode mode, string localRoot, string remoteRoot,
        IStateStore store, ExcludeMatcher filter, SyncPassOptions? options = null)
    {
        options ??= new SyncPassOptions();
        var progress = options.Progress;

        // 进度上报串行锁：双端并行扫描/并行哈希时多个线程同时上报，任意 IProgress 实现都必须能安全接收
        var progressGate = new object();
        void ReportProgress(Exec.SyncPassProgress e)
        {
            lock (progressGate)
            {
                progress?.Report(e);
            }
        }

        // 扫描计数：每 500 条目上报一次进度（含正在扫描的目录），结束时补报最终值。
        // 双端并行扫描共享计数器 → Interlocked；currentDir 双端交替写，仅为展示口径，不作同步。
        var scanned = 0;
        var currentDir = localRoot;

        void OnEntry(int _)
        {
            var n = Interlocked.Increment(ref scanned);
            if (n % 500 == 0)
                ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan,
                    ScannedItems: n, Current: currentDir));
        }
        void OnDirectory(string dir) => currentDir = dir;

        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: 0, Current: currentDir));
        // 双端并行扫描：扫描墙钟 ≈ 较慢一端（顺序扫描是 120 万级通道耗时的最大单项）
        var scanLocal = Task.Run(() => TreeScanner.Scan(localRoot, filter, OnEntry, OnDirectory, options.Cancel));
        var scanRemote = Task.Run(() => TreeScanner.Scan(remoteRoot, filter, OnEntry, OnDirectory, options.Cancel));
        try
        {
            Task.WaitAll(scanLocal, scanRemote);
        }
        catch (AggregateException ex)
        {
            throw ex.InnerExceptions[0];   // 还原原始异常（DirectoryNotFoundException/OCE 供上层语义化处理）
        }
        var local = scanLocal.Result;
        var remote = scanRemote.Result;
        scanned = local.Count + remote.Count;
        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: scanned, Current: currentDir));
        var baseline = store.LoadBaseline();

        options.Cancel.ThrowIfCancellationRequested();   // 阶段边界检查点
        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Diff));

        // 按需哈希：size 相同而 mtime 变了 → 哈希裁决内容是否真变（大目录下此阶段耗时最长，逐文件上报进度）
        var hashed = 0;
        void OnHashed(string path)
        {
            options.Cancel.ThrowIfCancellationRequested();   // 哈希阶段逐文件检查点（大文件哈希前先可取消）
            hashed++;
            ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Diff,
                ScannedItems: hashed, Current: path));
        }
        ResolveHashes(baseline, local, remote, localRoot, remoteRoot, OnHashed);

        // 先清理基线遗留，再比对：单向模式下目标端被删的条目当轮移除，
        // 比对时源端即为「新建」，同轮完成复活（真镜像），无需等下一轮。
        CleanupBaseline(mode, store, baseline, local.Keys, remote.Keys);

        var actions = SyncDiffer.Diff(mode, baseline, local, remote);
        return SyncExecutor.Execute(actions, localRoot, remoteRoot, store, options) with { ScannedEntries = scanned };
    }

    /// <summary>
    /// 按需哈希裁决：仅当「基线有哈希 + 当前文件 size 相同 + mtime 超出容差」才读文件计算。
    /// 哈希与基线一致（假变更，网盘常见）→ 把基线里的原时间戳写回被碰的一侧，自愈收敛；
    /// 写不回（只读共享等）→ 维持现状，下一轮继续按需裁决。
    /// 哈希不一致（真变更）→ 哈希附到当前条目上供比对判等。
    /// </summary>
    private static void ResolveHashes(Dictionary<string, FileEntry> baseline,
        Dictionary<string, FileEntry> local, Dictionary<string, FileEntry> remote,
        string localRoot, string remoteRoot, Action<string>? onHashed)
    {
        // 两侧并行：哈希裁决按文件全量读取（网络盘 IO 延迟主导），墙钟 ≈ 较慢一侧而非两侧之和
        var tLocal = Task.Run(() => ResolveSide(baseline, local, localRoot, onHashed));
        var tRemote = Task.Run(() => ResolveSide(baseline, remote, remoteRoot, onHashed));
        try
        {
            Task.WaitAll(tLocal, tRemote);
        }
        catch (AggregateException ex)
        {
            throw ex.InnerExceptions[0];
        }
    }

    private static void ResolveSide(Dictionary<string, FileEntry> baseline,
        Dictionary<string, FileEntry> side, string sideRoot, Action<string>? onHashed)
    {
        foreach (var (path, entry) in side.ToList())
        {
            if (entry.IsDir || entry.Hash is not null)
                continue;
            if (!baseline.TryGetValue(path, out var b) || b.Hash is null || b.IsDir)
                continue;
            if (entry.Size != b.Size || Math.Abs((entry.MtimeUtc - b.MtimeUtc).Ticks) <= MtimeTolerance.Ticks)
                continue;   // 尺寸不同必为真变更；时间戳容差内本来就不算变更

            onHashed?.Invoke(path);
            var hash = FileHasher.HashFile(Path.Combine(sideRoot, path.Replace('/', Path.DirectorySeparatorChar)));
            if (hash is null)
                continue;   // 读不了（被占用等）→ 退回元数据口径

            if (hash == b.Hash)
            {
                // 假变更：把「正」时间戳写回被碰的一侧（基线不动，避免另一侧被误判为已修改）
                try
                {
                    File.SetLastWriteTimeUtc(
                        Path.Combine(sideRoot, path.Replace('/', Path.DirectorySeparatorChar)), b.MtimeUtc);
                    side[path] = entry with { MtimeUtc = b.MtimeUtc, Hash = hash };
                }
                catch
                {
                    side[path] = entry with { Hash = hash };   // 写不回：保持哈希判等，下轮再试
                }
            }
            else
            {
                side[path] = entry with { Hash = hash };   // 真变更：带上哈希供比对判等
            }
        }
    }

    /// <summary>
    /// 清理基线遗留，保证比对稳定收敛：
    /// - 双向：两端当前都不存在的条目（如两端都删）移除；
    /// - 单向：目标端缺失的条目移除——比对时源端条目变「新建」，目标被删文件从源端复活（真镜像）。
    /// </summary>
    private static void CleanupBaseline(SyncMode mode, IStateStore store,
        Dictionary<string, FileEntry> baseline,
        IReadOnlyCollection<string> local, IReadOnlyCollection<string> remote)
    {
        var localSet = new HashSet<string>(local, StringComparer.OrdinalIgnoreCase);
        var remoteSet = new HashSet<string>(remote, StringComparer.OrdinalIgnoreCase);

        var stale = baseline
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
        {
            foreach (var path in stale)
                baseline.Remove(path);
            store.Remove(stale);
        }
    }
}
