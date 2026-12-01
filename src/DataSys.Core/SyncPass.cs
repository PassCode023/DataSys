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

        // 读不出来的目录：扫描器跳过它继续扫其余目录，这里收清单（双端并行扫描共用，加锁）
        var scanErrors = new List<ScanError>();
        void ReportUnreadable(bool isLocal, string rel, Exception ex)
        {
            var error = new ScanError(rel, isLocal, SyncExecutor.DescribeFailure(ex, includePath: true));
            lock (scanErrors) scanErrors.Add(error);
        }

        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: 0, Current: currentDir));
        // 双端并行扫描：扫描墙钟 ≈ 较慢一端（顺序扫描是 120 万级通道耗时的最大单项）
        var scanLocal = Task.Run(() => TreeScanner.Scan(localRoot, filter, OnEntry, OnDirectory, options.Cancel,
            (rel, ex) => ReportUnreadable(isLocal: true, rel, ex)));
        var scanRemote = Task.Run(() => TreeScanner.Scan(remoteRoot, filter, OnEntry, OnDirectory, options.Cancel,
            (rel, ex) => ReportUnreadable(isLocal: false, rel, ex)));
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
        ResolveHashes(baseline, local, remote, localRoot, remoteRoot, OnHashed, options.Cancel);

        // 读不出来的目录（v1.7.5）：其下路径本轮「未知」。快照里缺了一棵子树，比对器会把它当成「这一端已删除」
        // 并向对端传播——单向模式下目标端的文件被源端「删除」带走，双向模式下两端互相删。所以这些路径
        // 不参与基线清理、不产生任何动作（不拷不删、基线不动），其余目录照常同步；目录恢复可读后下一轮自然补齐
        scanErrors.Sort((a, b) => string.Compare(a.RelPath, b.RelPath, StringComparison.OrdinalIgnoreCase));
        var unreadable = new UnreadableScope(scanErrors.Select(e => e.RelPath));

        // 先清理基线遗留，再比对：单向模式下目标端被删的条目当轮移除，
        // 比对时源端即为「新建」，同轮完成复活（真镜像），无需等下一轮。
        CleanupBaseline(mode, store, baseline, local.Keys, remote.Keys, unreadable);

        var actions = SyncDiffer.Diff(mode, baseline, local, remote);
        actions.RemoveAll(a => unreadable.Covers(a.RelPath)
                              || (a.ToPath is not null && unreadable.Covers(a.ToPath)));   // 改名：旧路径与新路径都不许碰未知子树
        return SyncExecutor.Execute(actions, localRoot, remoteRoot, store, options) with
        {
            ScannedEntries = scanned,
            ScanErrors = scanErrors,
        };
    }

    /// <summary>
    /// 增量复查（v1.7.5）：只探测上一轮读不出来的目录是否恢复可读，不做任何比对与落盘。
    /// 每个目录试探一次读取（毫秒级，真空目录也算可读）；返回仍读不出来的清单（原因更新为本次探测结果）。
    /// 返回空 = 全部恢复可读或已被删除（删除同样交给全量通道按同步语义处理），调用方应立即安排一轮全量同步。
    /// 目录内部更深的子目录是否可读不在此检查——全量通道的逐目录隔离会给出精确清单。
    /// </summary>
    public static IReadOnlyList<ScanError> ProbeUnreadable(string localRoot, string remoteRoot,
        IReadOnlyList<ScanError> previous, CancellationToken cancel)
    {
        var still = new List<ScanError>();
        foreach (var e in previous)
        {
            cancel.ThrowIfCancellationRequested();
            var dir = Path.Combine(e.OnLocalSide ? localRoot : remoteRoot,
                e.RelPath.Replace('/', Path.DirectorySeparatorChar));
            if (ProbeDir(dir) is { } ex)
                still.Add(e with { Reason = SyncExecutor.DescribeFailure(ex, includePath: true) });
        }
        return still;
    }

    /// <summary>试探目录可读性：能读到内容（含真空目录）或已被删除 → null（都交给全量通道）；
    /// 其余读错误原样返回（上层翻译成用户能懂的原因）。</summary>
    internal static Exception? ProbeDir(string dir)
    {
        try
        {
            Directory.EnumerateFileSystemEntries(dir).Any();
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;   // 读不出来期间被用户删除：全量通道会按「这一端删除」的语义处理对端
        }
        catch (FileNotFoundException)
        {
            return null;   // 同上（路径被文件顶替等形状变化）
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ex;
        }
    }

    /// <summary>
    /// 按需哈希裁决：仅当「基线有哈希 + 当前文件 size 相同 + mtime 超出容差」才读文件计算。
    /// 哈希与基线一致（假变更，网盘常见）→ 把基线里的原时间戳写回被碰的一侧，自愈收敛；
    /// 写不回（只读共享等）→ 维持现状，下一轮继续按需裁决。
    /// 哈希不一致（真变更）→ 哈希附到当前条目上供比对判等。
    /// </summary>
    private static void ResolveHashes(Dictionary<string, FileEntry> baseline,
        Dictionary<string, FileEntry> local, Dictionary<string, FileEntry> remote,
        string localRoot, string remoteRoot, Action<string>? onHashed, CancellationToken cancel)
    {
        // 两侧并行：哈希裁决按文件全量读取（网络盘 IO 延迟主导），墙钟 ≈ 较慢一侧而非两侧之和
        var tLocal = Task.Run(() => ResolveSide(baseline, local, localRoot, onHashed, cancel));
        var tRemote = Task.Run(() => ResolveSide(baseline, remote, remoteRoot, onHashed, cancel));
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
        Dictionary<string, FileEntry> side, string sideRoot, Action<string>? onHashed, CancellationToken cancel)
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
            var hash = FileHasher.HashFile(Path.Combine(sideRoot, path.Replace('/', Path.DirectorySeparatorChar)), cancel);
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
    /// 读不出来的目录（<paramref name="unreadable"/>）之下的条目除外：它们在快照里「缺失」只是因为没读到。
    /// </summary>
    private static void CleanupBaseline(SyncMode mode, IStateStore store,
        Dictionary<string, FileEntry> baseline,
        IReadOnlyCollection<string> local, IReadOnlyCollection<string> remote,
        UnreadableScope unreadable)
    {
        var localSet = new HashSet<string>(local, StringComparer.OrdinalIgnoreCase);
        var remoteSet = new HashSet<string>(remote, StringComparer.OrdinalIgnoreCase);

        var stale = baseline
            .Where(kv => (mode switch
            {
                SyncMode.Bidirectional => !localSet.Contains(kv.Key) && !remoteSet.Contains(kv.Key),
                SyncMode.ToLocal => !localSet.Contains(kv.Key),      // 目标=本地
                SyncMode.ToRemote => !remoteSet.Contains(kv.Key),    // 目标=远程
                _ => false,
            }) && !unreadable.Covers(kv.Key))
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

/// <summary>
/// 本轮读不出来的目录集合：判定一条相对路径是否落在「未知子树」里（目录本身或它的任意后代）。
/// 没有读不出来的目录时零开销——比对与基线清理每条路径都要过一遍，百万条目的通道不能被它拖慢。
/// </summary>
internal sealed class UnreadableScope
{
    private readonly HashSet<string> _dirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    public UnreadableScope(IEnumerable<string> directories)
    {
        foreach (var dir in directories)
            _dirs.Add(dir);
        _lookup = _dirs.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public bool Covers(string relPath)
    {
        if (_dirs.Count == 0) return false;
        if (_lookup.Contains(relPath.AsSpan())) return true;
        // 自尾向头取每个祖先前缀：命中任一祖先即在该目录之下（开销只与路径深度有关，与目录个数无关）
        for (var cut = relPath.LastIndexOf('/'); cut > 0; cut = relPath.LastIndexOf('/', cut - 1))
            if (_lookup.Contains(relPath.AsSpan(0, cut))) return true;
        return false;
    }
}
