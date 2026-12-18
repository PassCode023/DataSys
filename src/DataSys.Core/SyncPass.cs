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

    /// <summary>哈希函数接缝（v2.0.0 S1-b）：替代进程级静态 FileHasher.HashOverride——
    /// 测试按次注入，不再有跨测试集合互踩的静态字段。null = 用 FileHasher.HashFile（SHA-256）。
    /// 参数为完整路径与取消令牌；返回 hex 小写哈希，null = 读不了（按「未知」保护）。</summary>
    public Func<string, CancellationToken, string?>? HashFile { get; init; }

    /// <summary>增量扫描快照（v2.0.0 S3）：非 null 时事件触发的通道只重扫脏目录，
    /// 全量通道完成后发布快照。null = 每轮整树扫描（默认行为）。</summary>
    public Scan.ScanSnapshotStore? Incremental { get; init; }

    /// <summary>强制本轮整树扫描（周期对账/手动/回退场景）。仅在 Incremental 非 null 时有意义。</summary>
    public bool ForceFullScan { get; init; }

    /// <summary>全量内容校验（v2.0.0 S4，仅手动触发）：常规通道结束后，对两端都在、元数据一致的
    /// 文件逐个比对内容哈希，发现「大小和修改时间都没变」的内容偏差并按语义修复。成本=把两端全部
    /// 文件各读一遍，只能手动触发。</summary>
    public bool VerifyAllContent { get; init; }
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
        Dictionary<string, FileEntry> local, remote;
        string? scanNote = null;
        IReadOnlyList<string>? incrementalScope = null;

        // 增量扫描（v2.0.0 S3 阶段一）：事件触发的通道只重扫脏目录；任一侧回退/失败 → 整轮全量
        //（全量发布快照，两条路径的产出对后续阶段完全同构；读不出来的目录走同一个上报入口）
        if (options.Incremental is { } incremental && !options.ForceFullScan)
        {
            var rLocal = Task.Run(() => incremental.TryScanSide(localRoot, filter, options.Cancel,
                (rel, ex) => ReportUnreadable(isLocal: true, rel, ex)));
            var rRemote = Task.Run(() => incremental.TryScanSide(remoteRoot, filter, options.Cancel,
                (rel, ex) => ReportUnreadable(isLocal: false, rel, ex)));
            try
            {
                Task.WaitAll(rLocal, rRemote);
            }
            catch (AggregateException ex)
            {
                throw ex.InnerExceptions[0];
            }
            if (rLocal.Result is { } rl && rRemote.Result is { } rr)
            {
                local = rl.Entries;
                remote = rr.Entries;
                scanned = local.Count + remote.Count;
                ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: scanned, Current: currentDir));
                scanNote = $"增量：重扫 {rl.RescannedDirs + rr.RescannedDirs}/{rl.TotalDirs + rr.TotalDirs} 个目录";
                // 比对范围（v2.0.0 S3 阶段二）：两侧本轮重扫目录的并集。任一侧出现根目录（""）
                // 等价于全量，不设范围。范围外的路径两侧快照自上一轮以来未变，比对/清理都不用碰
                var scope = rl.ScopeDirs.Concat(rr.ScopeDirs)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (!scope.Contains("") && scope.Count > 0)
                    incrementalScope = scope;
                options.Cancel.ThrowIfCancellationRequested();   // 阶段边界检查点
                ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Diff));
                goto afterScan;
            }
            // 任一侧回退 → 落到下面的全量扫描（快照随后由全量发布）。增量尝试期间上报的「读不了的目录」
            // 作废：全量会按完整视角重新上报，不清会在这里留下重复条目（清单与待重试计数翻倍）
            lock (scanErrors) scanErrors.Clear();
        }

        // 双端并行扫描：扫描墙钟 ≈ 较慢一端（顺序扫描是 120 万级通道耗时的最大单项）
        // v2.0.1：全量扫描开始前清脏标记（BeginFullScan），扫描期间到达的标脏活到发布之后
        var scanLocal = Task.Run(() =>
        {
            options.Incremental?.BeginFullScan(localRoot);
            return TreeScanner.Scan(localRoot, filter, OnEntry, OnDirectory, options.Cancel,
                (rel, ex) => ReportUnreadable(isLocal: true, rel, ex));
        });
        var scanRemote = Task.Run(() =>
        {
            options.Incremental?.BeginFullScan(remoteRoot);
            return TreeScanner.Scan(remoteRoot, filter, OnEntry, OnDirectory, options.Cancel,
                (rel, ex) => ReportUnreadable(isLocal: false, rel, ex));
        });
        try
        {
            Task.WaitAll(scanLocal, scanRemote);
        }
        catch (AggregateException ex)
        {
            throw ex.InnerExceptions[0];   // 还原原始异常（DirectoryNotFoundException/OCE 供上层语义化处理）
        }
        local = scanLocal.Result;
        remote = scanRemote.Result;
        scanned = local.Count + remote.Count;
        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: scanned, Current: currentDir));
        // 全量扫描里读不出来的目录标脏（v2.0.1）：它们不是经事件变脏的，不标的话之后的增量通道不再回访——
        // 从「读不了的目录」清单与重试武装里消失，界面显示一切正常，实际要等下一次对账才重新出现。
        // 标脏后每轮增量都重新试探：仍读不了就继续上报，恢复可读就当轮重扫补齐
        lock (scanErrors)
            foreach (var e in scanErrors)
                options.Incremental?.MarkDirDirty(e.OnLocalSide ? localRoot : remoteRoot, e.RelPath);
        options.Incremental?.PublishFull(localRoot, local);    // v2.0.0 S3：全量完成后发布快照
        options.Incremental?.PublishFull(remoteRoot, remote);

    afterScan:
        var baseline = store.LoadBaseline();

        // 增量比对（v2.0.0 S3 阶段二）：三方（本地/远程/基线）只取范围之内的条目参与比对与基线清理——
        // 范围外两侧快照自上一轮以来未变，参与比对的结果必然是「无动作」。改名/删除/新文件的全部
        // 判定输入都在范围之内（改名事件会同时标脏新旧父目录），语义与全量完全一致。
        // 范围 = 两侧重扫目录的并集，两侧快照都按它裁剪（v2.0.1 修复）：没重扫的那一侧，范围内目录
        // 自上一轮以来没有变动（事件、引擎自己的写入都会标脏），快照就是现状。旧实现各侧只取
        // 「自己重扫过的目录」——只有一侧的子目录变动时，另一侧参与比对的条目为空，被比对器当成
        // 「整个文件夹被删」：双向模式删掉本侧未变的文件、单向模式整目录重拷。
        // 目录条目本身也算范围内（「目录本身或其后代」）：子目录被删/被顶替时，对端的目录条目要像全量一样处置。
        Dictionary<string, FileEntry> baselineForDiff, localForDiff, remoteForDiff;
        if (incrementalScope is not null)
        {
            var scopeSet = new HashSet<string>(incrementalScope, StringComparer.OrdinalIgnoreCase);
            baselineForDiff = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in store.GetBaselinePathsUnder(scopeSet))
                if (baseline.TryGetValue(p, out var e))
                    baselineForDiff[p] = e;
            foreach (var d in incrementalScope)
                if (baseline.TryGetValue(d, out var dirEntry))
                    baselineForDiff[d] = dirEntry;
            // 两侧快照都按同一个范围裁剪，经快照的目录索引取（不遍历整份快照）
            localForDiff = options.Incremental!.EntriesUnder(localRoot, incrementalScope);
            remoteForDiff = options.Incremental.EntriesUnder(remoteRoot, incrementalScope);
        }
        else
        {
            baselineForDiff = baseline;
            localForDiff = local;
            remoteForDiff = remote;
        }

        options.Cancel.ThrowIfCancellationRequested();   // 阶段边界检查点
        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Diff));

        // 按需哈希：size 相同而 mtime 变了 → 哈希裁决内容是否真变（大目录下此阶段耗时最长，逐文件上报进度）
        // 只做比对范围内的条目（v2.0.1）：范围外的条目自上一轮以来没变，当时已裁决过；当时读不了的
        // 文件所在目录已被标脏（见 MarkPendingDirty），本轮必在范围之内——读不了的文件不会被漏掉
        var hashed = 0;
        void OnHashed(string path)
        {
            options.Cancel.ThrowIfCancellationRequested();   // 哈希阶段逐文件检查点（大文件哈希前先可取消）
            hashed++;
            ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Diff,
                ScannedItems: hashed, Current: path));
        }
        var (hashWrites, hashUnreadable) = ResolveHashes(baselineForDiff, localForDiff, remoteForDiff, localRoot, remoteRoot, OnHashed, options);

        // 首次同步内容比对（v1.7.6）：两端同尺寸、时间戳超出容差、基线没有哈希的候选文件，
        // 判冲突前先读内容——相同只补记基线（带哈希），不再产生「内容完全相同」的冲突副本。
        // 不是强制全量校验：只读准备判冲突/覆盖的候选，工作量与候选数成正比。
        var candidateUnreadable = ResolveContentCandidates(baselineForDiff, localForDiff, remoteForDiff, localRoot, remoteRoot, OnHashed, options);

        // 读不出来的目录（v1.7.5）：其下路径本轮「未知」。快照里缺了一棵子树，比对器会把它当成「这一端已删除」
        // 并向对端传播——单向模式下目标端的文件被源端「删除」带走，双向模式下两端互相删。所以这些路径
        // 不参与基线清理、不产生任何动作（不拷不删、基线不动），其余目录照常同步；目录恢复可读后下一轮自然补齐。
        // 哈希/内容裁决读不到的文件（v1.7.6）同理按「未知」保护：占用读不到就硬判「已修改」会复制占用文件
        // （再失败进重试风暴），两端都被碰过时还会产生无谓的冲突副本。下一轮自然重试。
        scanErrors.Sort((a, b) => string.Compare(a.RelPath, b.RelPath, StringComparison.OrdinalIgnoreCase));
        var unknownFiles = hashUnreadable.Concat(candidateUnreadable).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var unreadable = new UnreadableScope(scanErrors.Select(e => e.RelPath).Concat(unknownFiles));

        // 先清理基线遗留，再比对：单向模式下目标端被删的条目当轮移除，
        // 比对时源端即为「新建」，同轮完成复活（真镜像），无需等下一轮。
        CleanupBaseline(mode, store, baselineForDiff, localForDiff.Keys, remoteForDiff.Keys, unreadable);

        var actions = SyncDiffer.Diff(mode, baselineForDiff, localForDiff, remoteForDiff);
        actions.RemoveAll(a => unreadable.Covers(a.RelPath)
                              || (a.ToPath is not null && unreadable.Covers(a.ToPath)));   // 改名：旧路径与新路径都不许碰未知子树
        var executed = SyncExecutor.Execute(actions, localRoot, remoteRoot, store, options, baselineForDiff.Keys) with
        {
            ScannedEntries = scanned,
            ScanErrors = scanErrors,
        };
        var log = executed.LogEntries.ToList();
        if (unknownFiles.Count > 0)
        {
            var preview = string.Join("、", unknownFiles.Take(5));
            log.Insert(0, $"{unknownFiles.Count} 个文件暂时读不了（被占用等），本轮未同步、基线未动，稍后自动重试：{preview}{(unknownFiles.Count > 5 ? " 等" : "")}");
        }
        // 假变更自愈的时间戳写回（v1.7.6）进回声清单：写回触发的事件按「引擎亲手写入」抑制，
        // 不再被当成真实改动多跑一轮全量
        var normal = executed with
        {
            LogEntries = log,
            AffectedFiles = (executed.AffectedFiles ?? []).Concat(hashWrites).ToList(),
            UnknownFileCount = unknownFiles.Count,
            UnknownFiles = unknownFiles,
            ScanNote = scanNote,
        };
        var final = options.VerifyAllContent ? VerifyPhase(normal) : normal;
        MarkPendingDirty(options.Incremental, localRoot, remoteRoot, final);
        return final;

        // ---------- 全量内容校验（v2.0.0 S4，仅手动触发） ----------

        SyncPassResult VerifyPhase(SyncPassResult normal)
        {
            // 候选：两端都在、非目录、同尺寸、时间戳在容差内——元数据层面已一致的文件。
            // 尺寸/时间不一致的差异上面那轮全量同步刚处理完，不在校验范围
            var candidates = local.Values
                .Where(l => !l.IsDir && remote.TryGetValue(l.RelPath, out var r)
                            && !r.IsDir && r.Size == l.Size
                            && Math.Abs((l.MtimeUtc - r.MtimeUtc).Ticks) <= MtimeTolerance.Ticks)
                .Select(l => l.RelPath)
                .ToList();
            var verifyLog = new List<string>
            {
                $"全量内容校验开始：两端都在且元数据一致的文件共 {candidates.Count} 个，逐一比对内容（把两端各读一遍，可能耗时较长）",
            };
            var ct = options.Cancel;
            var actions = new List<ActionItem>();
            var unreadable = new List<string>();
            var hashVerified = 0;
            var hashBackfill = new List<FileEntry>();

            foreach (var path in candidates)
            {
                ct.ThrowIfCancellationRequested();
                hashVerified++;
                // 带上总数：界面显示「全量内容校验：已校验 N/M 个文件」并估算剩余时间（v2.0.1）
                ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Diff,
                    ScannedItems: hashVerified, Current: path, Total: candidates.Count, Done: hashVerified));
                var l = local[path];
                var r = remote[path];
                var hashL = HashFile(options, Path.Combine(localRoot, path.Replace('/', Path.DirectorySeparatorChar)), ct);
                if (hashL is null) { unreadable.Add(path); continue; }
                var hashR = HashFile(options, Path.Combine(remoteRoot, path.Replace('/', Path.DirectorySeparatorChar)), ct);
                if (hashR is null) { unreadable.Add(path); continue; }

                if (hashL == hashR)
                {
                    // 一致：基线没有哈希（旧基线/人工清过）就补记，此后无需再读这个文件
                    if (baseline.TryGetValue(path, out var b) && !b.IsDir && b.Hash != hashL)
                        hashBackfill.Add(b with { Hash = hashL });
                    continue;
                }

                // 内容不同：按模式与基线归属裁决（基线有哈希且与一侧一致 = 另一侧漂移，单向修复；
                // 都对不上/基线无哈希：双向按现有冲突规则时间新者保留，单向源端权威）
                if (mode != SyncMode.Bidirectional)
                {
                    var toRemote = mode == SyncMode.ToRemote;
                    actions.Add(new ActionItem(toRemote ? ActionKind.CopyToRemote : ActionKind.CopyToLocal,
                        path, Source: toRemote ? l : r));
                    continue;
                }
                var bHash = baseline.TryGetValue(path, out var bb) && !bb.IsDir ? bb.Hash : null;
                if (bHash == hashL)
                    actions.Add(new ActionItem(ActionKind.CopyToRemote, path, Source: l));   // 远程内容漂移 → 本地为准
                else if (bHash == hashR)
                    actions.Add(new ActionItem(ActionKind.CopyToLocal, path, Source: r));    // 本地内容漂移 → 远程为准
                else if (l.MtimeUtc >= r.MtimeUtc)
                    actions.Add(new ActionItem(ActionKind.ConflictLocalWins, path, Source: l));
                else
                    actions.Add(new ActionItem(ActionKind.ConflictRemoteWins, path, Source: r));
            }

            if (hashBackfill.Count > 0)
                store.Upsert(hashBackfill);   // 基线补记哈希：校验本身可以撤销（修错的文件都先存了历史）

            // 修复动作复用同一执行器：落位预检/覆盖前存档/冲突副本/复制后校验/S2-a 阻断全部同口径
            var repaired = actions.Count > 0
                ? SyncExecutor.Execute(actions, localRoot, remoteRoot, store, options, baseline.Keys)
                : null;

            verifyLog.Add($"全量内容校验结束：一致 {hashVerified - unreadable.Count - actions.Count(a => a.Kind is ActionKind.ConflictLocalWins or ActionKind.ConflictRemoteWins)} 个、" +
                          $"修复 {actions.Count(a => a.Kind is ActionKind.CopyToLocal or ActionKind.CopyToRemote)} 个、" +
                          $"冲突 {actions.Count(a => a.Kind is ActionKind.ConflictLocalWins or ActionKind.ConflictRemoteWins)} 个" +
                          (unreadable.Count > 0 ? $"、暂时读不了 {unreadable.Count} 个（可再次点击校验）" : ""));
            if (repaired is not null && repaired.Failures.Count > 0)
                foreach (var f in repaired.Failures.Take(20))
                    verifyLog.Add($"修复失败 {f.Action.RelPath}：{f.Reason}");

            var note = $"全量内容校验：{candidates.Count} 个候选，修复 {actions.Count(a => a.Kind is ActionKind.CopyToLocal or ActionKind.CopyToRemote)} 个" +
                       (unreadable.Count > 0 ? $"，{unreadable.Count} 个未校验" : "");
            // 常规通道里「暂时读不了」的文件必须带上（v2.0.1）：旧实现用校验清单覆盖了它——常规通道的
            // 未知文件从详情清单与待重试计数里消失，退避重试也不再武装，只能等下一次对账
            var mergedUnknown = normal.UnknownFiles.Concat(unreadable).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return normal with
            {
                Copied = normal.Copied + (repaired?.Copied ?? 0),
                Deleted = normal.Deleted + (repaired?.Deleted ?? 0),
                Conflicts = normal.Conflicts + (repaired?.Conflicts ?? 0),
                Renamed = normal.Renamed + (repaired?.Renamed ?? 0),
                Failures = [.. normal.Failures, .. repaired?.Failures ?? []],
                LogEntries = [.. verifyLog, .. normal.LogEntries, .. repaired?.LogEntries ?? []],
                AffectedFiles = (normal.AffectedFiles ?? []).Concat(repaired?.AffectedFiles ?? []).ToList(),
                ConflictDetails = [.. normal.ConflictDetails ?? [], .. repaired?.ConflictDetails ?? []],
                Actions = [.. normal.Actions ?? [], .. repaired?.Actions ?? []],
                UpBytes = normal.UpBytes + (repaired?.UpBytes ?? 0),
                DownBytes = normal.DownBytes + (repaired?.DownBytes ?? 0),
                UnknownFileCount = mergedUnknown.Count,
                UnknownFiles = mergedUnknown,
                ScanNote = note,
            };
        }
    }

    /// <summary>按范围裁剪条目：只留「范围目录本身或其后代」的条目（v2.0.1）。一趟遍历、祖先链上逐级查表，
    /// 开销与条目数 × 路径深度成正比，不随范围目录个数增长。</summary>
    /// <summary>把「还有未完成工作」的路径所在的目录在两端标脏（v2.0.1）：失败的动作、读不了的文件。
    /// 与上面「全量扫描时读不出来的目录标脏」合起来是一条不变量：一轮通道结束后，凡是还有未完成工作的
    /// 目录都是脏的——下一轮增量通道必然回访。否则下一轮无关变动触发的增量通道本轮「零失败」，
    /// 待重试清单被清空、退避重试解除武装，只能等下一次对账。正因如此，哈希裁决可以只做比对范围内的事。</summary>
    private static void MarkPendingDirty(ScanSnapshotStore? snapshots, string localRoot, string remoteRoot,
        Exec.SyncPassResult result)
    {
        if (snapshots is null) return;
        foreach (var f in result.Failures)
        {
            MarkPath(f.Action.RelPath);
            if (f.Action.ToPath is { } to) MarkPath(to);
        }
        foreach (var u in result.UnknownFiles)
            MarkPath(u);

        void MarkPath(string rel)
        {
            var cut = rel.LastIndexOf('/');
            var dir = cut > 0 ? rel[..cut] : "";
            snapshots.MarkDirDirty(localRoot, dir);
            snapshots.MarkDirDirty(remoteRoot, dir);
        }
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
    /// 单路径两端现状核实（v1.7.6 定点重试用）。返回（条目, null=确认不存在, 异常=读不到现状）。
    /// 不能用 FileInfo.Exists 区分「不存在」和「读不到」——它把访问拒绝等一切错误都报成 false，
    /// 误判成「已删除」会把删除传播到对端（数据丢失）。用 File.GetAttributes 的异常类型区分：
    /// 缺失抛 FileNotFound/DirectoryNotFound，读不到抛 IOException/UnauthorizedAccess 等。
    /// </summary>
    internal static (FileEntry? Entry, Exception? Error) StatPath(string root, string rel)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            var attrs = File.GetAttributes(full);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
                return (null, null);   // 与整树扫描同口径：重解析点不进快照
            if (attrs.HasFlag(FileAttributes.Directory))
            {
                var dir = new DirectoryInfo(full);
                return (new FileEntry(rel, 0, dir.LastWriteTimeUtc, IsDir: true), null);
            }
            var file = new FileInfo(full);
            return (new FileEntry(rel, file.Length, file.LastWriteTimeUtc, IsDir: false), null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, null);   // 确认不存在
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (null, ex);   // 读不到现状：未知，本轮不动
        }
    }

    /// <summary>
    /// 定点重试通道（v1.7.6）：上一轮失败的动作只重新核实这些路径的两端现状，并按与全量完全一致的
    /// 三方语义（按需哈希 + 内容比对 + 逐路径状态机 + 基线清理）重判重执行。单个文件被占用不再拖整棵树：
    /// 旧实现任何失败动作都让下一次自动重试走全量扫描+比对（退避期内每 5秒/15秒/45秒 把整棵树重扫一遍）。
    /// 读不到现状的路径本轮按「未知」保护（不拷不删、基线不动），作为失败继续留在重试队列。
    /// <paramref name="previousScanErrors"/> 原样带回：读不出来的目录按原有增量复查节奏另行恢复。
    /// </summary>
    public static SyncPassResult RetryFailed(SyncMode mode, string localRoot, string remoteRoot,
        IStateStore store, ExcludeMatcher filter, SyncPassOptions? options,
        IReadOnlyList<Exec.FailedAction> failedActions, IReadOnlyList<Model.ScanError> previousScanErrors)
    {
        options ??= new SyncPassOptions();
        var progress = options.Progress;
        var progressGate = new object();
        void ReportProgress(Exec.SyncPassProgress e)
        {
            lock (progressGate)
            {
                progress?.Report(e);
            }
        }

        // 同一路径可能有多条失败动作（删除+复制配对都失败等）：按路径去重，取第一条作为代表
        var byPath = new Dictionary<string, Exec.FailedAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in failedActions)
            byPath.TryAdd(f.Action.RelPath, f);

        ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: 0));
        var local = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var remote = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var carried = new List<Exec.FailedAction>();
        var statOk = new List<string>();
        var n = 0;
        foreach (var (path, first) in byPath)
        {
            options.Cancel.ThrowIfCancellationRequested();
            var (le, lerr) = StatPath(localRoot, path);
            var (re, rerr) = StatPath(remoteRoot, path);
            ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Scan, ScannedItems: ++n, Current: path));
            if (lerr is not null || rerr is not null)
            {
                var err = lerr ?? rerr;
                carried.Add(new Exec.FailedAction(first.Action,
                    $"仍无法确认该路径的现状：{SyncExecutor.DescribeFailure(err!, includePath: true)}，本轮未动，稍后自动重试"));
                continue;   // 读不到现状 = 未知：不拷不删、基线不动（与整树扫描的未知子树同一口径）
            }
            if (le is not null) local[path] = le;
            if (re is not null) remote[path] = re;
            statOk.Add(path);
        }

        var baseline = store.LoadBaseline();

        // 与全量通道同一套裁决：按需哈希 + 首次同步同尺寸候选内容比对（读不到的按未知保护）
        var (retryWrites, retryUnreadable) = ResolveHashes(baseline, local, remote, localRoot, remoteRoot, null, options);
        retryUnreadable.AddRange(ResolveContentCandidates(baseline, local, remote, localRoot, remoteRoot, null, options));
        var unknown = new UnreadableScope(retryUnreadable);
        var diffCandidates = statOk.Where(p => !unknown.Covers(p)).ToList();

        // 只允许清理自己核实过的路径：不传 candidatePaths 会把「不在子集里」的全部基线当成遗留误删
        CleanupBaseline(mode, store, baseline, local.Keys, remote.Keys, unknown, diffCandidates);
        var actions = SyncDiffer.DiffPaths(mode, baseline, local, remote, diffCandidates);
        var executed = SyncExecutor.Execute(actions, localRoot, remoteRoot, store, options, baseline.Keys);

        var log = new List<string>();
        if (carried.Count > 0)
            log.Add($"{carried.Count} 个路径仍读不到现状，保持不动，稍后自动重试");
        log.Add($"定点重试：核实 {byPath.Count} 个失败路径，剩余 {executed.Failures.Count + carried.Count} 个待重试");
        log.AddRange(executed.LogEntries);
        // 带回来的失败也要走进度事件：UI 的失败清单来自 Progress（与 SyncExecutor 同一渠道），不走这里就不显示
        foreach (var c in carried)
            ReportProgress(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Execute,
                Total: byPath.Count, Done: byPath.Count, Current: c.Action.RelPath,
                LogLine: $"{c.Action.RelPath} — {c.Reason}", Failure: c));
        return executed with
        {
            Failures = executed.Failures.Concat(carried).ToList(),
            LogEntries = log,
            ScannedEntries = -1,               // 不动「上轮扫描总数」（UI 外推口径）
            ScanErrors = previousScanErrors,   // 目录复查按原有节奏继续
            AffectedFiles = (executed.AffectedFiles ?? []).Concat(retryWrites).ToList(),
            UnknownFileCount = retryUnreadable.Count,
            UnknownFiles = retryUnreadable,
        };
    }

    /// <summary>
    /// 按需哈希裁决：仅当「基线有哈希 + 当前文件 size 相同 + mtime 超出容差」才读文件计算。
    /// 哈希与基线一致（假变更，网盘常见）→ 把「正」时间戳写回被碰的一侧，自愈收敛；
    /// 写不回（只读共享等）→ 维持现状，下一轮继续按需裁决。
    /// 哈希不一致（真变更）→ 哈希附到当前条目上供比对判等。
    /// 读不到的文件（v1.7.6）经 onUnreadable 上报，按「未知」保护，不再退回元数据口径。
    /// 返回（时间戳写回的路径记录——进回声清单, 读不到的文件清单）。
    /// </summary>
    /// <summary>哈希入口：优先用 options 注入的函数（v2.0.0 S1-b 测试接缝），否则真实计算 SHA-256。
    /// 注入函数与真实实现同一契约：读取失败返回 null（按「未知」保护），绝不打断同步主流程。</summary>
    private static string? HashFile(SyncPassOptions options, string fullPath, CancellationToken cancel)
    {
        if (options.HashFile is not { } injected)
            return FileHasher.HashFile(fullPath, cancel);
        try
        {
            return injected(fullPath, cancel);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static (List<Exec.AffectedWrite> Writes, List<string> Unreadable) ResolveHashes(Dictionary<string, FileEntry> baseline,
        Dictionary<string, FileEntry> local, Dictionary<string, FileEntry> remote,
        string localRoot, string remoteRoot, Action<string>? onHashed, SyncPassOptions options)
    {
        var cancel = options.Cancel;
        // 两侧并行：哈希裁决按文件全量读取（网络盘 IO 延迟主导），墙钟 ≈ 较慢一侧而非两侧之和
        var tLocal = Task.Run(() => ResolveSide(baseline, local, localRoot, onHashed, options));
        var tRemote = Task.Run(() => ResolveSide(baseline, remote, remoteRoot, onHashed, options));
        try
        {
            Task.WaitAll(tLocal, tRemote);
        }
        catch (AggregateException ex)
        {
            throw ex.InnerExceptions[0];
        }
        var writes = new List<Exec.AffectedWrite>(tLocal.Result.Writes.Count + tRemote.Result.Writes.Count);
        writes.AddRange(tLocal.Result.Writes);
        writes.AddRange(tRemote.Result.Writes);
        var unreadable = new List<string>(tLocal.Result.Unreadable.Count + tRemote.Result.Unreadable.Count);
        unreadable.AddRange(tLocal.Result.Unreadable);
        unreadable.AddRange(tRemote.Result.Unreadable);
        return (writes, unreadable);
    }

    private static (List<Exec.AffectedWrite> Writes, List<string> Unreadable) ResolveSide(Dictionary<string, FileEntry> baseline,
        Dictionary<string, FileEntry> side, string sideRoot, Action<string>? onHashed, SyncPassOptions options)
    {
        var cancel = options.Cancel;
        var writebacks = new List<Exec.AffectedWrite>();
        var unreadable = new List<string>();
        foreach (var path in side.Keys.ToList())   // 只快照键：循环内只改值、不增删键（整表 ToList 每轮多分配一倍）
        {
            var entry = side[path];
            if (entry.IsDir || entry.Hash is not null)
                continue;
            if (!baseline.TryGetValue(path, out var b) || b.Hash is null || b.IsDir)
                continue;
            if (entry.Size != b.Size || Math.Abs((entry.MtimeUtc - b.MtimeUtc).Ticks) <= MtimeTolerance.Ticks)
                continue;   // 尺寸不同必为真变更；时间戳容差内本来就不算变更

            onHashed?.Invoke(path);
            var fullPath = Path.Combine(sideRoot, path.Replace('/', Path.DirectorySeparatorChar));
            var hash = HashFile(options, fullPath, cancel);
            if (hash is null)
            {
                unreadable.Add(path);   // v1.7.6：读不了按未知保护（不退回元数据口径，见 Run）
                continue;
            }

            if (hash == b.Hash)
            {
                // 假变更：把「正」时间戳写回被碰的一侧（基线不动，避免另一侧被误判为已修改）
                try
                {
                    File.SetLastWriteTimeUtc(fullPath, b.MtimeUtc);
                    side[path] = entry with { MtimeUtc = b.MtimeUtc, Hash = hash };
                    // 写回是引擎亲手改磁盘：进回声清单（按写回后的期望元数据核实），事件不再被当成真实改动（v1.7.6）
                    writebacks.Add(Exec.AffectedWrite.Written(fullPath, entry.Size, b.MtimeUtc));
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
        return (writebacks, unreadable);
    }

    /// <summary>
    /// 首次同步内容比对（v1.7.6）：两端都存在、同尺寸、时间戳超出容差、且基线没有哈希的候选文件，
    /// 在比对器把它们判成冲突/覆盖之前先读内容。相同 → 哈希附到两端条目上（比对器按已一致处理，
    /// MarkSynced 带哈希落基线，此后无需重读）；不同 → 哈希照常附上（冲突/复制的判定更准）。
    /// 读不到的文件按「未知」保护。返回读不到的文件清单。
    /// </summary>
    private static List<string> ResolveContentCandidates(Dictionary<string, FileEntry> baseline,
        Dictionary<string, FileEntry> local, Dictionary<string, FileEntry> remote,
        string localRoot, string remoteRoot, Action<string>? onHashed, SyncPassOptions options)
    {
        var cancel = options.Cancel;
        var unreadable = new List<string>();
        foreach (var path in local.Keys.ToList())   // 只快照键：循环内只改值、不增删键
        {
            var l = local[path];
            if (l.IsDir || !remote.TryGetValue(path, out var r) || r.IsDir)
                continue;
            if (l.Size != r.Size)
                continue;   // 尺寸不同必为真差异，无需读内容
            if (l.Hash is not null && r.Hash is not null)
                continue;   // 哈希已在手，比对器自己能判
            if (baseline.TryGetValue(path, out var b) && b.Hash is not null)
                continue;   // 基线有哈希：ResolveHashes 已裁决过这条路径
            if (Math.Abs((l.MtimeUtc - r.MtimeUtc).Ticks) <= MtimeTolerance.Ticks)
                continue;   // 两端时间戳在容差内：比对器本来就不判变更，无需读内容

            onHashed?.Invoke(path);
            var lh = HashFile(options, Path.Combine(localRoot, path.Replace('/', Path.DirectorySeparatorChar)), cancel);
            if (lh is null)
            {
                unreadable.Add(path);
                continue;
            }
            var rh = HashFile(options, Path.Combine(remoteRoot, path.Replace('/', Path.DirectorySeparatorChar)), cancel);
            if (rh is null)
            {
                unreadable.Add(path);
                continue;
            }
            local[path] = l with { Hash = lh };
            remote[path] = r with { Hash = rh };
        }
        return unreadable;
    }

    /// <summary>
    /// 清理基线遗留，保证比对稳定收敛：
    /// - 双向：两端当前都不存在的条目（如两端都删）移除；
    /// - 单向：目标端缺失的条目移除——比对时源端条目变「新建」，目标被删文件从源端复活（真镜像）。
    /// 读不出来的目录（<paramref name="unreadable"/>）之下的条目除外：它们在快照里「缺失」只是因为没读到。
    /// <paramref name="candidatePaths"/>：只在这些路径里找遗留（全量通道不传 = 全部基线键；
    /// 定点重试只允许清理自己核实过的路径，不得凭「不在子集里」误删全量基线）。
    /// </summary>
    private static void CleanupBaseline(SyncMode mode, IStateStore store,
        Dictionary<string, FileEntry> baseline,
        IReadOnlyCollection<string> local, IReadOnlyCollection<string> remote,
        UnreadableScope unreadable, IEnumerable<string>? candidatePaths = null)
    {
        var localSet = new HashSet<string>(local, StringComparer.OrdinalIgnoreCase);
        var remoteSet = new HashSet<string>(remote, StringComparer.OrdinalIgnoreCase);

        var stale = (candidatePaths ?? baseline.Keys)
            .Where(p => baseline.ContainsKey(p) && (mode switch
            {
                SyncMode.Bidirectional => !localSet.Contains(p) && !remoteSet.Contains(p),
                SyncMode.ToLocal => !localSet.Contains(p),      // 目标=本地
                SyncMode.ToRemote => !remoteSet.Contains(p),    // 目标=远程
                _ => false,
            }) && !unreadable.Covers(p))
            .Select(p => p)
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
    private readonly string[]? _small;   // 目录数很少（事件通道的范围通常只有一到几个）：直比不走祖先哈希

    public UnreadableScope(IEnumerable<string> directories)
    {
        foreach (var dir in directories)
            _dirs.Add(dir);
        _lookup = _dirs.GetAlternateLookup<ReadOnlySpan<char>>();
        _small = _dirs.Count is > 0 and <= 16 ? [.. _dirs] : null;
    }

    public bool Covers(string relPath)
    {
        if (_dirs.Count == 0) return false;
        if (_small is { } small)
        {
            // 增量通道每轮要用它裁剪两端整份快照（20 万条目）：逐级祖先哈希一轮几十毫秒，
            // 直比只做几次向量化前缀比较
            var k = relPath.AsSpan();
            foreach (var d in small)
            {
                if (d.Length == 0) return true;   // 范围含根目录：全部覆盖
                if (k.Equals(d, StringComparison.OrdinalIgnoreCase)) return true;
                if (k.Length > d.Length && k[d.Length] == '/'
                    && k.StartsWith(d, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        if (_lookup.Contains(relPath.AsSpan())) return true;
        // 自尾向头取每个祖先前缀：命中任一祖先即在该目录之下（开销只与路径深度有关，与目录个数无关）
        for (var cut = relPath.LastIndexOf('/'); cut > 0; cut = relPath.LastIndexOf('/', cut - 1))
            if (_lookup.Contains(relPath.AsSpan(0, cut))) return true;
        return false;
    }
}
