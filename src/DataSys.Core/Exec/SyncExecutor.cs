using DataSys.Core.Hashing;
using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Core.Exec;

/// <summary>单条动作执行失败信息。v2.1 B4：Advice = 面向用户的「怎么办」（可选，源兼容）。</summary>
public sealed record FailedAction(ActionItem Action, string Reason, string? Advice = null);

/// <summary>
/// 一条「引擎亲手写入/删除」的记录（回声抑制用）：除路径外还带期望的落盘元数据。
/// 监听事件按路径命中回声清单后，再用它核实磁盘现状——元数据仍吻合才是自身写入的回声，
/// 对不上（用户随后修改/删除/新建）必须按真实改动触发通道，绝不能按路径一刀切吞掉
/// （旧实现只记路径：用户改/删刚同步的文件会被无限吞掉，v1.7.3 及以前靠「回声空轮清空索引」意外自愈）。
/// Size &lt; 0 = 元数据未知（只能按路径判定）。
/// </summary>
public sealed record AffectedWrite(string Path, bool ExpectsExist, bool IsDir, long Size, DateTime MtimeUtc)
{
    /// <summary>引擎写入的文件（复制/改名落位）。</summary>
    public static AffectedWrite Written(string path, long size, DateTime mtimeUtc) => new(path, true, false, size, mtimeUtc);

    /// <summary>引擎创建的目录。</summary>
    public static AffectedWrite Dir(string path) => new(path, true, true, 0, DateTime.MinValue);

    /// <summary>引擎删除的路径（tmp 改名离开 / 目标文件删除）：应当已不存在。</summary>
    public static AffectedWrite Gone(string path) => new(path, false, false, 0, DateTime.MinValue);

    /// <summary>只记路径、不核元数据（旧语义回退）。</summary>
    public static AffectedWrite PathOnly(string path) => new(path, true, false, -1, DateTime.MinValue);
}

/// <summary>一次同步通道的执行结果。AffectedFiles=本轮引擎亲手写入/删除的对端记录（供回声抑制核实）；ScannedEntries=本轮两端扫描到的条目总数（-1=未知）。</summary>
public sealed record SyncPassResult(
    int Copied,
    int Deleted,
    int Conflicts,
    int Renamed,
    IReadOnlyList<FailedAction> Failures,
    IReadOnlyList<string> LogEntries,
    IReadOnlyList<AffectedWrite>? AffectedFiles = null,
    int ScannedEntries = -1,
    IReadOnlyList<ConflictResult> ConflictDetails = null!,
    IReadOnlyList<SyncActionRecord> Actions = null!,
    long UpBytes = 0,
    long DownBytes = 0)
{
    /// <summary>扫描时读不出来的目录：其下路径本轮未处理（不拷不删、基线不动），其余照常同步。</summary>
    public IReadOnlyList<ScanError> ScanErrors { get; init; } = [];

    /// <summary>哈希/内容裁决读不到的文件数（本轮按「未知」保护：不拷不删、基线不动，下一轮自然重试）。</summary>
    public int UnknownFileCount { get; init; }

    /// <summary>本轮按「未知」保护的文件相对路径清单（v1.9 上行界面：详情面板红框、待重试计数、退避重试）。</summary>
    public IReadOnlyList<string> UnknownFiles { get; init; } = [];

    /// <summary>扫描说明（v2.0.0 S3）：增量通道显示「增量：重扫 N/M 个目录」，全量通道为 null。</summary>
    public string? ScanNote { get; init; }
}

/// <summary>一条文件级同步动作记录（供 UI「最近同步文件」表展示）。</summary>
public sealed record SyncActionRecord(
    DateTime TimeUtc,
    string Kind,        // 复制 / 冲突 / 删除 / 重命名
    string Direction,   // 本地→远程 / 远程→本地
    string RelPath,
    long Bytes,
    bool Success,
    string? Detail,     // 补充信息：冲突副本名 / 失败原因 / 重命名去向
    string Summary = ""); // 用户可读的一句话描述（UI 动作列直接展示）

/// <summary>本次运行以来的累计统计（跨轮累积，不被空轮询清零）。</summary>
public sealed record CumulativeStats(long Copied, long Deleted, long Renamed, long Conflicts, long Failed)
{
    public static CumulativeStats Empty { get; } = new(0, 0, 0, 0, 0);
}

/// <summary>一条冲突裁决的结构化结果（供 UI 冲突表展示）。</summary>
public sealed record ConflictResult(
    string RelPath,
    string Reason,          // 两端各自修改过 / 两端各自新建
    string WinnerSide,      // 本地 / 远程
    DateTime WinnerTimeUtc,
    string LoserSide,       // 本地 / 远程
    string? ConflictCopy,   // 败方副本文件名（null=无旧版）
    bool Synced);           // 新版本是否已落到另一端

/// <summary>
/// 动作执行器：对真实文件系统执行复制/删除/冲突副本，并为成功动作更新基线。
/// 复制走「临时文件 + 原子改名」，保留源时间戳；被占用文件记为失败留给上层重试，不污染基线。
/// 小文件（≤4MB）复制并发化（网络盘逐文件 RTT 主导），目录创建/冲突/改名/大文件保持串行；
/// 日志与动作记录按原动作顺序合并，对外语义与串行完全一致。
/// </summary>
public static class SyncExecutor
{
    public const string TmpSuffix = ".datasync-tmp";

    /// <summary>默认排除规则：引擎自身的临时文件与冲突副本（可被任务配置覆盖）。</summary>
    public static readonly string[] DefaultExclusions = [$"*{TmpSuffix}", "*.conflict-*"];

    /// <summary>上轮日志展示上限（保留最新一段）。v1.4.4 声称此上限但从未落地：
    /// 首轮 60 万动作时整份日志进 UI（31MB 文本，主窗体日志框塞入一次 UI 线程阻塞 76 秒）。</summary>
    public const int MaxLogLines = 200;

    /// <summary>动作记录展示上限（保留最新一段）；「最近同步文件」表与累计计数不受影响。</summary>
    public const int MaxActionRecords = 500;

    /// <summary>小文件并行复制的大小阈值（≤ 此值的文件参与并行；大文件串行避免带宽争抢与限速失真）。</summary>
    public const int SmallFileParallelMaxBytes = 4 * 1024 * 1024;

    /// <summary>默认并行度：网络盘小文件耗时由逐文件 RTT 主导，4 路已能显著缩短墙钟且不至于压满带宽。</summary>
    public const int DefaultParallelCopyDegree = 4;

    /// <summary>测试接缝：覆盖并行度；null = 默认。生产代码不得设置。</summary>
    internal static int? ParallelCopyDegreeOverride;

    /// <summary>测试接缝：每个并行小文件复制前调用（模拟网络往返延迟）。生产代码不得设置。</summary>
    internal static Action? BeforeParallelCopyDelay;

    /// <summary>测试接缝：文件复制完成后、源端稳定性复核前调用（参数=源文件完整路径，
    /// 测试借它在复制窗口内追加源文件）。生产代码不得设置。</summary>
    internal static Action<string>? CopyStabilityHook;

    /// <summary>执行动作清单。<paramref name="baselinePaths"/> = 本轮基线快照的全部相对路径
    /// （v1.8.1 目录级删除保护用）：目录删除只删其中「已知」的子项，删完仍有剩余内容则整个
    /// 文件夹保留——目标自建文件/冲突副本/排除文件不得被递归删除连带带走。null = 无基线视图，
    /// 目录按全部未知内容处理（保守保留）。生产调用方（SyncPass.Run/RetryFailed）总是传入。</summary>
    public static SyncPassResult Execute(IReadOnlyList<ActionItem> actions,
        string localRoot, string remoteRoot, IStateStore store, SyncPassOptions? options = null,
        IReadOnlyCollection<string>? baselinePaths = null)
    {
        options ??= new SyncPassOptions();
        int copied = 0, deleted = 0, renamed = 0;
        var conflictResults = new List<ConflictResult>();
        var records = new List<SyncActionRecord>();
        var failures = new List<FailedAction>();
        var log = new List<string>();
        var affected = new List<AffectedWrite>();   // 本轮引擎亲手写入/删除的对端记录（回声抑制 + 元数据核实用）
        var progress = options.Progress;
        BandwidthPacer? pacer = options.SpeedLimitBytesPerSecond is > 0
            ? new BandwidthPacer(options.SpeedLimitBytesPerSecond.Value)
            : null;
        var baseline = new BaselineRecorder(store);
        long upBytes = 0, downBytes = 0;
        var total = actions.Count;
        var done = 0;
        long bytesDone = 0;
        var startedUtc = DateTime.UtcNow;
        // v2.1 B3：执行阶段待传总字节（只计复制动作的非目录源；冲突/改名/删除不产生复制字节）
        var bytesTotal = actions
            .Where(a => a.Kind is ActionKind.CopyToRemote or ActionKind.CopyToLocal)
            .Where(a => a.Source is { IsDir: false })
            .Sum(a => a.Source!.Size);
        var fileProgressGate = new object();
        var lastFileProgressAt = DateTime.MinValue;
        // 本轮复制已写入的对端路径（含并行段）：类型冲突的「删除 + 复制」配对里，
        // 删除段晚于复制段执行——再删一次会把刚同步过去的文件当成「旧目录」删掉，
        // 同步内容当轮在对端消失、下一轮对账才补回（v1.7.4 前的实际行为）
        var writtenThisPass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int ReadDone() => Interlocked.CompareExchange(ref done, 0, 0);

        void Report(string? current = null, string? logLine = null, FailedAction? failure = null,
            long? bytesDoneSnapshot = null, long currentBytesDone = -1, long currentBytesTotal = -1)
            => progress?.Report(new SyncPassProgress(SyncProgressPhase.Execute, total, ReadDone(), current, logLine,
                failure, bytesDoneSnapshot ?? bytesDone, startedUtc,
                BytesTotal: bytesTotal, CurrentBytesDone: currentBytesDone, CurrentBytesTotal: currentBytesTotal));

        void ReportEnd()
            => progress?.Report(new SyncPassProgress(SyncProgressPhase.Execute, total, ReadDone(), null,
                null, null, bytesDone, startedUtc, DateTime.UtcNow, BytesTotal: bytesTotal));   // LogLine 不带：成功事件已报过，避免双重记账

        // v2.1 B3：大文件文件内进度（串行路径专用；按时间节流 ≥100ms 或块完成时上报）
        void OnFileProgress(ActionItem action, long currentBytesDone, long currentBytesTotal)
        {
            var now = DateTime.UtcNow;
            bool due;
            lock (fileProgressGate)
            {
                due = ShouldEmitFileProgress(currentBytesDone, currentBytesTotal, now - lastFileProgressAt);
                if (due) lastFileProgressAt = now;
            }
            if (!due) return;
            Report(current: $"[{SideName(action.Kind)}] {action.RelPath}",
                bytesDoneSnapshot: bytesDone + currentBytesDone,
                currentBytesDone: currentBytesDone, currentBytesTotal: currentBytesTotal);
        }

        // 复制/冲突/重命名动作按原顺序执行；删除动作统一排后（目录删除再排最后、由深到浅）。
        // 单次线性分流——不得用 List.Contains 逐条筛（O(N×D)，整树删除会卡死）。
        var deletes = new List<ActionItem>();
        var nonDeletes = new List<ActionItem>();
        foreach (var action in actions)
        {
            if (action.Kind is ActionKind.DeleteLocal or ActionKind.DeleteRemote)
                deletes.Add(action);
            else
                nonDeletes.Add(action);
        }

        // 小文件复制分流：≤4MB 的纯复制动作进并行桶，其余（目录/冲突/改名/补记/大文件）走串行段
        var degree = ParallelCopyDegreeOverride ?? DefaultParallelCopyDegree;
        var parallelSlots = new (string? Log, SyncActionRecord? Record, AffectedWrite? Affected, AffectedWrite? AffectedTmp, long Bytes, bool Up)[nonDeletes.Count];
        var parallelIndexes = new List<int>();
        var sequentialIndexes = new List<int>();
        var parallelEnabled = degree > 1;
        for (var i = 0; i < nonDeletes.Count; i++)
        {
            var a = nonDeletes[i];
            if (parallelEnabled
                && a.Kind is ActionKind.CopyToRemote or ActionKind.CopyToLocal
                && a.Source is { IsDir: false }
                && a.Source.Size <= SmallFileParallelMaxBytes)
                parallelIndexes.Add(i);
            else
                sequentialIndexes.Add(i);
        }

        try
        {
            // ---------- 串行段（目录创建 / 冲突 / 改名 / 补记基线 / 大文件复制，按原相对顺序） ----------
            foreach (var i in sequentialIndexes)
            {
                var action = nonDeletes[i];
                options.Cancel.ThrowIfCancellationRequested();   // 动作边界检查点：取消后已完成动作保持落位，未开始的不执行
                Report(current: $"[{SideName(action.Kind)}] {action.RelPath}");
                try
                {
                    ExecuteNonDelete(action, i, parallelSlots, localRoot, remoteRoot, baseline, log, records,
                        failures, affected, conflictResults, options, pacer, writtenThisPass,
                        ref copied, ref deleted, ref renamed, ref bytesDone, ref upBytes, ref downBytes,
                        onFileProgress: (d, t) => OnFileProgress(action, d, t));
                    done++;   // 成功才算完成（失败在异常路径记录，不计入）
                    Report(logLine: log[^1]);
                }
                catch (OperationCanceledException)
                {
                    throw;   // 取消不是失败：向上传播给通道收尾，不进失败清单/重试
                }
                catch (Exception ex)
                {
                    RecordFailure(action, ex, log, records, failures,
                        (logLine, _, failed) => Report(logLine: logLine, failure: failed));
                    AddFailedTmpEcho(action, localRoot, remoteRoot, affected);
                }
            }

            // ---------- 并行段（小文件复制）：结果进槽，段后按原动作顺序合并 ----------
            if (parallelIndexes.Count > 0)
            {
                try
                {
                    Parallel.ForEach(parallelIndexes,
                        new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = options.Cancel },
                        i =>
                        {
                            var action = nonDeletes[i];
                            if (options.Cancel.CanBeCanceled)
                                options.Cancel.ThrowIfCancellationRequested();
                            Report(current: $"[{SideName(action.Kind)}] {action.RelPath}");
                            FailedAction? failed = null;
                            try
                            {
                                BeforeParallelCopyDelay?.Invoke();   // 测试接缝（模拟逐文件网络往返）
                                ExecuteNonDelete(action, i, parallelSlots, localRoot, remoteRoot, baseline, log,
                                    records, failures, affected, conflictResults, options, pacer, writtenThisPass,
                                    ref copied, ref deleted, ref renamed, ref bytesDone, ref upBytes, ref downBytes,
                                    parallel: true);
                                // 完成即递增 done 并上报：取消（CancelAtDone 类）可在并行段中途生效，
                                // 否则整段并行完成后才被取消语义看见
                                Interlocked.Increment(ref done);
                                Report(logLine: parallelSlots[i].Log);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                failed = new FailedAction(action, DescribeFailure(ex), DescribeAdvice(ex));
                                lock (failures)
                                {
                                    failures.Add(failed);
                                }
                                parallelSlots[i] = (FailureLine(action, ex), FailureRecord(action, ex), null, null, 0, false);
                                Report(logLine: FailureLine(action, ex), failure: failed);
                                lock (affected)
                                {
                                    AddFailedTmpEcho(action, localRoot, remoteRoot, affected);
                                }
                            }
                        });
                }
                catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
                {
                    throw ex.InnerExceptions[0];   // 取消不是失败：还原后向上传播
                }

                // 按原动作顺序合并并行段结果：日志/记录/受影响路径的顺序与串行完全一致。
                // 失败动作的进度事件已在并行体内上报，这里不再重复。
                foreach (var i in parallelIndexes.OrderBy(x => x))
                {
                    var slot = parallelSlots[i];
                    if (slot.Record is null)
                        continue;   // 取消后未执行的槽
                    log.Add(slot.Log!);
                    records.Add(slot.Record);
                    if (slot.Record!.Success)
                    {
                        copied++;
                        bytesDone += slot.Bytes;
                        if (slot.Up) upBytes += slot.Bytes; else downBytes += slot.Bytes;
                        affected.Add(slot.Affected!);
                        writtenThisPass.Add(slot.Affected!.Path);
                        if (slot.AffectedTmp is not null)
                            affected.Add(slot.AffectedTmp);   // tmp 事件必须同样纳入回声抑制
                    }
                }
            }

            // ---------- 删除段（目录删除最后、由深到浅，先删内容再删空壳） ----------
            foreach (var action in deletes
                         .OrderBy(a => TargetIsDir(localRoot, remoteRoot, a) ? 1 : 0)
                         .ThenByDescending(a => a.RelPath.Count(c => c == '/')))
            {
                options.Cancel.ThrowIfCancellationRequested();
                // 类型冲突的「删除 + 复制」配对：复制段已把同名目录顶替成本轮写入的文件，
                // 这里的删除是冗余的——真删会把刚同步的内容删掉、下一轮对账才补回（v1.7.4）
                var targetPath = action.Kind == ActionKind.DeleteLocal
                    ? FullPath(localRoot, action.RelPath)
                    : FullPath(remoteRoot, action.RelPath);
                if (File.Exists(targetPath) && writtenThisPass.Contains(targetPath))
                {
                    log.Add($"跳过删除 {SideName(action.Kind)} {action.RelPath}（目标已由本轮复制顶替）");
                    Report(logLine: log[^1]);
                    continue;
                }
                Report(current: $"[{SideName(action.Kind)}] {action.RelPath}");
                try
                {
                    var keptDir = Delete(localRoot, remoteRoot, action, baseline, log, options, baselinePaths, affected);
                    done++;
                    Report(logLine: log[^1]);
                    deleted++;
                    records.Add(new SyncActionRecord(DateTime.UtcNow, "删除", SideName(action.Kind), action.RelPath, 0, true, null,
                        Summary: keptDir
                            ? $"保留了 {action.RelPath}（里面还有非同步内容）"
                            : SideName(action.Kind) == "本地→远程" ? "删除了远程的文件" : "删除了本地的文件"));
                }
                catch (OperationCanceledException)
                {
                    throw;   // 取消不是失败：向上传播给通道收尾，不进失败清单/重试
                }
                catch (Exception ex)
                {
                    var failed = new FailedAction(action, DescribeFailure(ex), DescribeAdvice(ex));
                    failures.Add(failed);
                    log.Add($"失败 删除（{SideName(action.Kind)}）{action.RelPath}：{DescribeFailure(ex)}");
                    records.Add(new SyncActionRecord(DateTime.UtcNow, "删除", SideName(action.Kind), action.RelPath, 0, false, DescribeFailure(ex),
                        Summary: $"删除（{SideName(action.Kind)}，未完成）"));
                    Report(logLine: log[^1], failure: failed);
                }
            }

            ReportEnd();   // 末事件带通道结束时刻，供 UI 计算耗时/速度
        }
        finally
        {
            baseline.Flush();   // 收尾/取消/异常统一落库：已完成动作的基线必须完整（契约测试锁定）
        }

        // 展示清单上限：只截 log/records（进 UI 的清单），保留最新一段；
        // 计数（copied/deleted/…）与 failures 是语义数据，不受上限影响
        if (log.Count > MaxLogLines)
            log.RemoveRange(0, log.Count - MaxLogLines);
        if (records.Count > MaxActionRecords)
            records.RemoveRange(0, records.Count - MaxActionRecords);

        return new SyncPassResult(copied, deleted, conflictResults.Count, renamed, failures, log, affected)
        {
            ScannedEntries = -1,
            ConflictDetails = conflictResults,
            Actions = records,
            UpBytes = upBytes,
            DownBytes = downBytes,
        };
    }

    // ---------- 非 delete 动作的执行（串行段与并行段共用；并行段只会传入纯文件复制） ----------

    private static void ExecuteNonDelete(ActionItem action, int slotIndex,
        (string? Log, SyncActionRecord? Record, AffectedWrite? Affected, AffectedWrite? AffectedTmp, long Bytes, bool Up)[] parallelSlots,
        string localRoot, string remoteRoot, BaselineRecorder baseline,
        List<string> log, List<SyncActionRecord> records, List<FailedAction> failures, List<AffectedWrite> affected,
        List<ConflictResult> conflictResults,
        SyncPassOptions options, BandwidthPacer? pacer, HashSet<string> writtenThisPass,
        ref int copied, ref int deleted, ref int renamed, ref long bytesDone, ref long upBytes, ref long downBytes,
        bool parallel = false, Action<long, long>? onFileProgress = null)
    {
        switch (action.Kind)
        {
            case ActionKind.CopyToRemote:
            {
                var (line, len, mtimeUtc) = Copy(localRoot, remoteRoot, action, baseline, options, pacer,
                    parallel ? null : onFileProgress);
                var record = (SyncActionRecord?)null;
                var affectedPath = FullPath(remoteRoot, action.RelPath);
                AffectedWrite affectedWrite;
                AffectedWrite? affectedTmp = null;
                if (!action.Source!.IsDir)
                {
                    record = new SyncActionRecord(DateTime.UtcNow, "复制", "本地→远程", action.RelPath, len, true, null, Summary: "复制到远程");
                    // 回声元数据用复制前后取样一致的源端状态，不再对源文件二次 stat（v1.7.6）
                    affectedWrite = AffectedWrite.Written(affectedPath, len, mtimeUtc);
                    affectedTmp = AffectedWrite.Gone(affectedPath + TmpSuffix);   // tmp 已改名离开：回声核实按「应当不存在」处理
                    if (!parallel)
                    {
                        copied++;   // 目录创建不计入复制数（并行段的计数在合并时统一累加，避免双重记账）
                        bytesDone += len;
                        upBytes += len;
                        writtenThisPass.Add(affectedPath);   // 并行段由合并段单线程登记（HashSet 非线程安全）
                    }
                }
                else
                {
                    affectedWrite = AffectedWrite.Dir(affectedPath);
                }
                Commit(slotIndex, parallelSlots, line, record, affectedWrite, affectedTmp, len, true, log, records, affected, parallel);
                break;
            }
            case ActionKind.CopyToLocal:
            {
                var (line, len, mtimeUtc) = Copy(remoteRoot, localRoot, action, baseline, options, pacer,
                    parallel ? null : onFileProgress);
                SyncActionRecord? record = null;
                var affectedPath = FullPath(localRoot, action.RelPath);
                AffectedWrite affectedWrite;
                AffectedWrite? affectedTmp = null;
                if (!action.Source!.IsDir)
                {
                    record = new SyncActionRecord(DateTime.UtcNow, "复制", "远程→本地", action.RelPath, len, true, null, Summary: "复制到本地");
                    affectedWrite = AffectedWrite.Written(affectedPath, len, mtimeUtc);
                    affectedTmp = AffectedWrite.Gone(affectedPath + TmpSuffix);
                    if (!parallel)
                    {
                        copied++;
                        bytesDone += len;
                        downBytes += len;
                        writtenThisPass.Add(affectedPath);   // 并行段由合并段单线程登记（HashSet 非线程安全）
                    }
                }
                else
                {
                    affectedWrite = AffectedWrite.Dir(affectedPath);
                }
                Commit(slotIndex, parallelSlots, line, record, affectedWrite, affectedTmp, len, false, log, records, affected, parallel);
                break;
            }
            case ActionKind.ConflictLocalWins:
            {
                // 冲突/改名/补记只走串行段（parallel 恒为 false）
                var c = ResolveConflict(localRoot, remoteRoot, "本地", "远程", action, baseline, log, options, pacer);
                conflictResults.Add(c);
                records.Add(new SyncActionRecord(DateTime.UtcNow, "冲突", "本地→远程", c.RelPath, 0, true, c.ConflictCopy, Summary: "解决冲突：采用了本地的版本"));
                AddConflictAffected(action, c, remoteRoot, "远程", affected);
                break;
            }
            case ActionKind.ConflictRemoteWins:
            {
                var c = ResolveConflict(remoteRoot, localRoot, "远程", "本地", action, baseline, log, options, pacer);
                conflictResults.Add(c);
                records.Add(new SyncActionRecord(DateTime.UtcNow, "冲突", "远程→本地", c.RelPath, 0, true, c.ConflictCopy, Summary: "解决冲突：采用了远程的版本"));
                AddConflictAffected(action, c, localRoot, "本地", affected);
                break;
            }
            case ActionKind.RenameRemote:
                Rename(remoteRoot, action, baseline, log, options);
                renamed++;
                records.Add(new SyncActionRecord(DateTime.UtcNow, "重命名", "本地→远程", $"{action.RelPath} → {action.ToPath}", 0, true, null, Summary: "重命名远程的文件"));
                affected.Add(AffectedWrite.Written(FullPath(remoteRoot, action.ToPath!), action.Source!.Size, action.Source.MtimeUtc));
                // v2.0.1：旧路径也要进清单——移动改动了两个目录，收尾按清单给引擎写过的目录标脏时，
                // 旧目录不能漏（漏了下一轮增量会拿旧目录的过期快照比对，凭空多出一个「幽灵文件」）
                affected.Add(AffectedWrite.Gone(FullPath(remoteRoot, action.RelPath)));
                break;
            case ActionKind.RenameLocal:
                Rename(localRoot, action, baseline, log, options);
                renamed++;
                records.Add(new SyncActionRecord(DateTime.UtcNow, "重命名", "远程→本地", $"{action.RelPath} → {action.ToPath}", 0, true, null, Summary: "重命名本地的文件"));
                affected.Add(AffectedWrite.Written(FullPath(localRoot, action.ToPath!), action.Source!.Size, action.Source.MtimeUtc));
                affected.Add(AffectedWrite.Gone(FullPath(localRoot, action.RelPath)));   // 同上：旧目录也要标脏
                break;
            case ActionKind.MarkSynced:
                baseline.Upsert(action.Source!);   // 仅补记基线，无文件操作
                log.Add($"已一致 {action.RelPath}（内容相同，无需复制）");   // 必须留日志行：Execute 末尾取 log[^1] 上报
                break;
        }
    }

    /// <summary>冲突动作的回声记录：落位文件（胜方元数据）+ 被替换旧版的副本文件。
    /// 此前落位路径不在清单里，每个冲突之后必跟一轮空扫描（v1.7.4 补上）。</summary>
    private static void AddConflictAffected(ActionItem action, ConflictResult c,
        string loserRoot, string loserSideName, List<AffectedWrite> affected)
    {
        affected.Add(AffectedWrite.Written(FullPath(loserRoot, c.RelPath), action.Source!.Size, action.Source.MtimeUtc));
        if (c.ConflictCopy is not null)
            affected.Add(AffectedFromFile(FullPath(loserRoot, c.ConflictCopy)));   // 副本是移动落位的：按实际磁盘元数据记
    }

    /// <summary>按磁盘现状给已存在的文件造一条回声记录；读不到就退回「只记路径」的旧语义。</summary>
    private static AffectedWrite AffectedFromFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
                return AffectedWrite.Written(path, fi.Length, fi.LastWriteTimeUtc);
        }
        catch
        {
            // 元数据读不到：退回只记路径
        }
        return AffectedWrite.PathOnly(path);
    }

    /// <summary>成功动作的日志/记录/受影响记录落地：串行段直接进列表，并行段写结果槽（段后按原序合并）。
    /// tmp 与最终路径一样进受影响清单（tmp 按「应当已不存在」记录）——引擎自己创建的临时文件触发的
    /// 监听事件必须被回声抑制，否则每个复制轮之后必跟一轮空扫描（v1.7.4）。</summary>
    private static void Commit(int slotIndex,
        (string? Log, SyncActionRecord? Record, AffectedWrite? Affected, AffectedWrite? AffectedTmp, long Bytes, bool Up)[] parallelSlots,
        string line, SyncActionRecord? record, AffectedWrite affectedWrite, AffectedWrite? affectedTmp, long bytes, bool up,
        List<string> log, List<SyncActionRecord> records, List<AffectedWrite> affected, bool parallel)
    {
        if (!parallel)
        {
            log.Add(line);
            if (record is not null)
                records.Add(record);
            affected.Add(affectedWrite);
            if (affectedTmp is not null)
                affected.Add(affectedTmp);
        }
        else
        {
            parallelSlots[slotIndex] = (line, record, affectedWrite, affectedTmp, bytes, up);
        }
    }

    private static string FailureLine(ActionItem action, Exception ex)
        => $"失败 {KindText(action.Kind)}（{SideName(action.Kind)}）{action.RelPath}：{DescribeFailure(ex)}";

    // Windows 系统错误码（HResult 的低 16 位）
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int PathTooLongCode = unchecked((int)0x800700CE);
    private const int DiskFull = unchecked((int)0x80070070);
    private const int InvalidDrive = unchecked((int)0x80070013);
    private const int NotReady = unchecked((int)0x80070015);
    private const int BadNetPath = unchecked((int)0x80070035);
    private const int NetNameDeleted = unchecked((int)0x80070040);
    private const int FileCorrupt = unchecked((int)0x80070570);
    /// <summary>ERROR_UNEXP_NET_ERR：映射盘上单个目录偶发读失败（现场 v1.7.4：Z 盘一个目录报此错）。</summary>
    private const int UnexpectedNetworkError = unchecked((int)0x8007003B);

    /// <summary>
    /// 失败原因的面向用户文本（结果明细「失败原因」列、详情面板、日志行共用）：系统常见错误翻译成直白中文；
    /// 程序自己给出的中文说明与无法识别的错误原样保留，不丢细节。
    /// includePath：通道级错误用——翻译后把系统消息里引号内的路径接在后面（「没有访问权限：C:\…」），
    /// 否则用户只知道没权限、不知道是哪个目录；文件级失败有「失败文件」列，不需要。
    /// </summary>
    public static string DescribeFailure(Exception ex, bool includePath = false)
    {
        // 先按系统错误码翻译：系统异常的英文消息里嵌着文件路径，路径含中文时不能被当成
        // 「程序自己的中文说明」而原样返回（本产品的用户同步的就是中文文件名）。
        // 程序自身只会抛「找不到目录/文件」和普通 IO 异常，错误码都不在下表里，不会被盖掉
        var raw = ex.Message ?? "";
        var known = ex.HResult switch
        {
            SharingViolation or LockViolation => "文件正被其他程序占用，暂时无法读写",
            AccessDenied => "没有访问权限（文件可能是只读，或需要更高权限）",
            PathTooLongCode => "路径太长，超出了系统允许的长度",
            DiskFull => "磁盘空间已满",
            InvalidDrive => "盘符无效（移动盘或网络盘已断开）",
            NotReady => "设备未就绪（移动盘或网络盘没有连接）",
            BadNetPath => "网络路径不可用（网络盘或共享文件夹无法访问）",
            NetNameDeleted => "网络连接已中断（网络盘连接被断开）",
            UnexpectedNetworkError => "出现了意外的网络错误（网络盘或共享文件夹的连接不稳定）",
            FileCorrupt => "文件或目录已损坏，无法读取",
            _ => null,
        };
        if (known is null)
        {
            if (HasChineseOutsideQuotes(raw))
                return raw;   // 已是中文（程序自己的说明，或中文系统上的系统消息）
            if (ex is DirectoryNotFoundException or FileNotFoundException)
                known = "文件或文件夹不存在（可能已被移动或删除，或网络盘、移动盘未连接）";
            else
                return ex is IOException ? $"读写文件时出错（{raw}）" : raw;   // 原文保留在括号里（含路径）
        }

        // known 是一句不含路径的翻译：需要时把系统消息里引号内的路径接上
        var path = includePath ? QuotedSegment(raw) : null;
        return path is null ? known : $"{known}：{path}";
    }

    /// <summary>
    /// v2.1 B4：面向用户的「怎么办」——按既有 HResult 表给出可行动建议（DescribeFailure 只答为什么）。
    /// </summary>
    public static string DescribeAdvice(Exception ex)
    {
        var advice = ex.HResult switch
        {
            SharingViolation or LockViolation => "关闭正在使用该文件的程序，稍后自动重试，或点『重新扫描同步』立即重试",
            AccessDenied => "检查文件只读属性与共享权限，或用管理员身份运行",
            PathTooLongCode => "缩短文件或文件夹路径后重试",
            DiskFull => "清理磁盘空间后自动重试",
            InvalidDrive or NotReady or BadNetPath or NetNameDeleted or UnexpectedNetworkError
                => "检查网络盘或共享连接，恢复后自动重试",
            FileCorrupt => "检查磁盘或文件完整性后重试",
            _ => null,
        };
        if (advice is not null) return advice;
        if (ex is DirectoryNotFoundException or FileNotFoundException)
            return "检查路径是否存在或网络盘是否已连接，恢复后重新扫描";
        return "点『打开日志目录』查看详情，排除后点『重新扫描同步』";
    }

    /// <summary>系统英文消息里第一段单引号内的内容（通常是出问题的路径）；没有引号则返回 null。</summary>
    private static string? QuotedSegment(string message)
    {
        var start = message.IndexOf('\'');
        if (start < 0) return null;
        var end = message.IndexOf('\'', start + 1);
        return end > start + 1 ? message[(start + 1)..end] : null;
    }

    /// <summary>消息在引号之外是否含中文。系统的英文消息会把文件路径嵌在单引号里，路径里的汉字不算「已是中文」。</summary>
    private static bool HasChineseOutsideQuotes(string message)
    {
        var inQuotes = false;
        foreach (var c in message)
        {
            if (c == '\'') inQuotes = !inQuotes;
            else if (!inQuotes && c is >= '\u4E00' and <= '\u9FFF') return true;
        }
        return false;
    }

    private static SyncActionRecord FailureRecord(ActionItem action, Exception ex)
        => new(DateTime.UtcNow, KindText(action.Kind), SideName(action.Kind), action.RelPath, 0, false, DescribeFailure(ex),
            Summary: $"{KindText(action.Kind)}（{SideName(action.Kind)}，未完成）");

    /// <summary>失败动作的进度事件与失败清单落地。</summary>
    private static void RecordFailure(ActionItem action, Exception ex, List<string> log,
        List<SyncActionRecord> records, List<FailedAction> failures, Action<string?, string?, FailedAction?> report)
    {
        var failed = new FailedAction(action, DescribeFailure(ex), DescribeAdvice(ex));
        failures.Add(failed);
        log.Add(FailureLine(action, ex));
        records.Add(FailureRecord(action, ex));
        report(log[^1], null, failed);
    }

    /// <summary>失败的文件复制也要把 tmp 的回声记录带走（清理已把它删掉 →「应当不存在」）：
    /// 否则 tmp 的创建/删除事件每轮都算真实改动，防抖一轮接一轮，完全无视退避节奏
    /// （真实 exe 烟测实锤：锁定目标时 2Hz 重试风暴、3 秒白存 8 份历史归档）。</summary>
    private static void AddFailedTmpEcho(ActionItem action, string localRoot, string remoteRoot,
        List<AffectedWrite> affected)
    {
        if (action.Source is null || action.Source.IsDir)
            return;   // 目录复制/删除动作没有 tmp
        var dstRoot = action.Kind == ActionKind.CopyToRemote ? remoteRoot : localRoot;
        affected.Add(AffectedWrite.Gone(FullPath(dstRoot, action.RelPath) + TmpSuffix));
    }

    // ---------- 重命名 ----------

    /// <summary>在指定一侧把 RelPath 移动为 ToPath（源端已改名，对端跟着移动；Move 保留内容与时间戳）。</summary>
    private static void Rename(string sideRoot, ActionItem action, BaselineRecorder baseline, List<string> log, SyncPassOptions options)
    {
        var oldPath = FullPath(sideRoot, action.RelPath);
        var newPath = FullPath(sideRoot, action.ToPath!);

        if (!File.Exists(oldPath))
        {
            if (File.Exists(newPath))
                return;   // 已移动过（重试/重复执行），幂等成功
            throw new FileNotFoundException($"重命名源不存在：{oldPath}");
        }

        if (Directory.Exists(newPath))
        {
            // v2.0.0 S2-a：整树存档失败必须放弃让位——目标目录原样保留，按失败重试
            if (!ArchiveTree(sideRoot, action.ToPath!, options))
                throw new IOException("历史整树存档失败，为保护旧版本未让位：目标目录原样保留，稍后自动重试");
            Directory.Delete(newPath, recursive: true);
        }
        if (File.Exists(newPath))
        {
            // 目标名被占（扫描之后对端才出现的文件，或重试）：与覆盖/删除同口径——先存档再让位。
            // v2.0.1：这是历史开启时唯一一处绕过存档的覆盖路径（S2-a 的漏网点），存档失败即放弃
            var occupied = options.History?.Archive(sideRoot, action.ToPath!);
            if (occupied is { Ok: false })
                throw new IOException($"历史存档失败，为保护旧版本未覆盖/未删除：{occupied.Error}");
            MakeWritable(newPath);
            File.Delete(newPath);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);

        File.Move(oldPath, newPath);
        File.SetLastWriteTimeUtc(newPath, action.Source!.MtimeUtc);   // 与基线/源端严格一致（真实配对场景本就相同）

        baseline.Remove(action.RelPath);
        baseline.Upsert(action.Source! with { RelPath = action.ToPath! });
        log.Add($"重命名 {SideName(action.Kind)} {action.RelPath} → {action.ToPath}");
    }

    // ---------- 复制 ----------

    /// <summary>执行一次复制（临时文件 + 原子改名 + 源端稳定性守卫 + 可选回读校验），
    /// 返回日志行与落位元数据（长度/修改时间取自复制前后取样一致的源端状态）。</summary>
    private static (string Line, long Length, DateTime MtimeUtc) Copy(string srcRoot, string dstRoot, ActionItem action,
        BaselineRecorder baseline, SyncPassOptions options, BandwidthPacer? pacer,
        Action<long, long>? onFileProgress = null)
    {
        var rel = action.RelPath;
        var src = FullPath(srcRoot, rel);
        var dst = FullPath(dstRoot, rel);

        if (action.Source!.IsDir)
        {
            Directory.CreateDirectory(dst);
            var dirMtime = Directory.GetLastWriteTimeUtc(dst);
            baseline.Upsert(new FileEntry(rel, 0, dirMtime, IsDir: true));
            return ($"目录 {SideName(action.Kind)} {rel}", 0, dirMtime);
        }

        // 复制前取样源端元数据（v1.7.6 稳定性守卫）。FileInfo 是惰性的：旧实现第一次真正读它
        // 是在复制完成之后——基线记的是「复制结束那一刻」的源文件状态，拷出去的却是复制过程中
        // 读到的内容。源文件在复制期间继续变化（正在录制的视频、增长的日志、没下完的文件）时，
        // 目标端是截断的却被记成已同步：单向模式目标端永远截断，双向模式下一轮把截断文件
        // 拷回来覆盖源端。复制前后各取样一次，对不上就放弃本次复制。
        var srcInfo = new FileInfo(src);
        var beforeLength = srcInfo.Length;
        var beforeMtimeUtc = srcInfo.LastWriteTimeUtc;

        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

        var tmp = dst + TmpSuffix;
        string sourceHash;
        try
        {
            // 源端打不开在这里失败——此时还没动历史库、没动目标（旧实现先存历史再开源文件，
            // 被占用的源文件每轮重试都白存一份相同旧版，把真正的历史版本挤出份数上限）
            using (var inStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var outStream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // 边拷边算源端 SHA-256（不产生额外读取）；逐块检查取消令牌：
                // 大文件传输中途也要能响应停止/编辑任务（v1.7.4 前整个循环没有检查点）
                using var sha = System.Security.Cryptography.SHA256.Create();
                var buffer = new byte[1024 * 1024];
                long copiedBytes = 0;
                int read;
                while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    options.Cancel.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, read, buffer, 0);
                    outStream.Write(buffer, 0, read);
                    copiedBytes += read;
                    onFileProgress?.Invoke(copiedBytes, beforeLength);   // 文件内进度（调用方负责节流）
                    pacer?.WaitPermitted(read);   // 限速：按配额休眠补齐
                }
                sha.TransformFinalBlock([], 0, 0);
                sourceHash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            }

            // 稳定性守卫：复制期间源文件还在变 → 拷到的内容不完整。丢弃临时文件不落位、
            // 不记基线、不存历史，按失败留给下一轮自动重试（到时源端已稳定则正常补上）
            CopyStabilityHook?.Invoke(src);
            var afterInfo = new FileInfo(src);
            if (afterInfo.Length != beforeLength || afterInfo.LastWriteTimeUtc != beforeMtimeUtc)
                throw new IOException("源文件在复制期间仍在变化（可能正在被写入），本次复制已放弃，稍后自动重试");

            // 复制后校验：回读目标临时文件比对哈希，防传输/网盘写损坏
            if (options.VerifyAfterCopy)
            {
                options.Cancel.ThrowIfCancellationRequested();
                var writtenHash = FileHasher.HashFile(tmp, options.Cancel);
                if (writtenHash != sourceHash)
                    throw new IOException($"复制校验失败：目标哈希 {writtenHash ?? "<读取失败>"} ≠ 源哈希 {sourceHash}");
            }

            // 目标处是同名目录 → 让位（类型冲突场景）。放在复制成功之后、落位之前（v1.8.1）：
            // 旧实现先整树存档+删除目标目录、之后才打开源文件——源被占用/已消失时目标目录已被删，
            // 内容只剩存档，重试期间目标一直缺内容。现在源确认可读、内容完整后（临时文件已写完）
            // 才动目标：复制失败路径目标整树原样保留、零白存归档。
            if (Directory.Exists(dst))
            {
                // v2.0.0 S2-a：整树存档失败必须放弃让位——目标目录原样保留，按失败重试
                if (!ArchiveTree(dstRoot, rel, options))
                    throw new IOException("历史整树存档失败，为保护旧版本未让位：目标目录原样保留，稍后自动重试");
                Directory.Delete(dst, recursive: true);
            }

            // 落位预检 + 旧版存档，都只发生在即将改名落位之前。预检=独占写打开目标一次：
            // 目标被占用（打开中的文档/杀软锁定）时改名必然失败，那就别白存历史——
            // 在存档之前就按占用失败交给退避重试（真实 exe 烟测实锤：重试风暴期间 3 秒白存 8 份归档）。
            // 预检通过后与 Move 之间仍有毫秒级竞争窗口，那一轮的存档是必要代价。
            if (File.Exists(dst))
            {
                MakeWritable(dst);
                using (new FileStream(dst, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                }
                // v2.0.0 S2-a：存档失败必须阻断覆盖（安全网失效时继续覆盖=旧版无声丢失），按失败重试
                var archive = options.History?.Archive(dstRoot, rel);
                if (archive is { Ok: false })
                    throw new IOException($"历史存档失败，为保护旧版本未覆盖：{archive.Error}");
            }
            MakeWritable(dst);                                // 目标可能是只读文件（网盘常见）
            File.Move(tmp, dst, overwrite: true);
            File.SetLastWriteTimeUtc(dst, beforeMtimeUtc);
        }
        catch
        {
            TryDeleteFile(tmp);                               // 不留半个临时文件
            throw;
        }

        baseline.Upsert(new FileEntry(rel, beforeLength, beforeMtimeUtc, IsDir: false, Hash: sourceHash));
        return ($"复制 {SideName(action.Kind)} {rel}（{beforeLength} B）", beforeLength, beforeMtimeUtc);
    }

    // ---------- 冲突 ----------

    /// <summary>
    /// 冲突裁决落盘：被替换一侧的旧版改名存为副本，保留版本复制过去，两端恢复一致；
    /// 日志只留一行摘要，结构化详情进 ConflictResult（UI 冲突表展示）。
    /// </summary>
    private static ConflictResult ResolveConflict(string winnerRoot, string loserRoot, string winnerSide, string loserSide,
        ActionItem action, BaselineRecorder baseline, List<string> log, SyncPassOptions options, BandwidthPacer? pacer)
    {
        var rel = action.RelPath;
        var loserPath = FullPath(loserRoot, rel);
        string? conflictName = null;
        var winnerTimeUtc = action.Source!.MtimeUtc;
        var loserHadFile = File.Exists(loserPath);   // 移动前取样：旧版是否存在决定「修改过/新建」措辞
        var reason = loserHadFile ? "两端各自修改过" : "两端各自新建";

        if (loserHadFile)
        {
            // v2.0.0 S2-a：败方旧版必须先进历史库，失败则整个冲突动作失败（旧版原样保留，稍后重试）
            var archive = options.History?.Archive(loserRoot, rel);
            if (archive is { Ok: false })
                throw new IOException($"历史存档失败，为保护旧版本未覆盖：{archive.Error}");
            var conflictPath = ConflictPath(loserPath);
            File.Move(loserPath, conflictPath);
            conflictName = Path.GetFileName(conflictPath);
        }
        // 败方是同名目录时不再在这里先删（v1.8.1）：让位交给下面 Copy 的顶替分支——它在保留版本
        // 复制成功、落位之前才整树存档+删除，源端打不开时败方目录原样保留（旧实现在源确认可读
        // 之前就把整树删了，复制再失败则内容只剩存档）。

        // 复用普通复制把保留版本落到被替换一侧（方向按冲突种类还原，不依赖目录名）
        var copyAction = action.Kind == ActionKind.ConflictLocalWins
            ? action with { Kind = ActionKind.CopyToRemote }
            : action with { Kind = ActionKind.CopyToLocal };
        log.Add(Copy(winnerRoot, loserRoot, copyAction, baseline, options, pacer).Line);

        // 日志只留一行摘要；表格化详情由 UI 冲突表呈现
        log.Add(conflictName is null
            ? $"冲突 {rel}：{reason}。已保留{winnerSide}的版本，两边已同步一致"
            : $"冲突 {rel}：{reason}。已保留{winnerSide}的版本，{loserSide}的旧版另存为 {conflictName}，两边已同步一致");
        return new ConflictResult(rel, reason, winnerSide, winnerTimeUtc, loserSide, conflictName, Synced: true);
    }

    private static string ConflictPath(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        for (var i = 0; ; i++)
        {
            var candidate = Path.Combine(dir, i == 0
                ? $"{name}.conflict-{stamp}{ext}"
                : $"{name}.conflict-{stamp}-{i}{ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    /// <summary>把 sideRoot 下 relDir 目录树里的现存文件逐个存入历史库（整树顶替/删除前的兜底，
    /// v1.7.4：此前 Directory.Delete(recursive) 整树删除完全不进历史库，目录内容直接丢失）。
    /// v2.0.0 S2-a：返回是否全部存档成功——任一文件失败或枚举失败都返回 false，
    /// 调用方必须放弃让位（目标树原样保留），绝不「尽力而为」地删掉没存上档的内容。</summary>
    private static bool ArchiveTree(string sideRoot, string relDir, SyncPassOptions options)
    {
        if (options.History is null)
            return true;
        var root = FullPath(sideRoot, relDir);
        List<string> files;
        try
        {
            files = [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)];
        }
        catch
        {
            return false;   // 枚举失败：无法保证逐文件存档 → 放弃让位
        }
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(sideRoot, file).Replace('\\', '/');
            try
            {
                if (!options.History.Archive(sideRoot, rel).Ok)
                    return false;
            }
            catch
            {
                return false;   // 存档异常同按失败处理：宁可整树保留也不删没存上档的内容
            }
        }
        return true;
    }

    // ---------- 删除 ----------

    /// <summary>
    /// 删除一个文件或目录。返回是否为「保留的目录」（v1.8.1 目录级删除保护）：
    /// 目录只删基线已知的子项（逐个存历史），删完仍有剩余内容（目标自建文件/冲突副本/排除文件）
    /// 则整个文件夹保留——旧实现 Directory.Delete(recursive) 会把这些内容连带删除且不进历史库。
    /// 回声清单（affected）由本方法按实际删掉的路径登记。
    /// </summary>
    private static bool Delete(string localRoot, string remoteRoot, ActionItem action,
        BaselineRecorder baseline, List<string> log, SyncPassOptions options,
        IReadOnlyCollection<string>? baselinePaths, List<AffectedWrite> affected)
    {
        var sideRoot = action.Kind == ActionKind.DeleteLocal ? localRoot : remoteRoot;
        var target = FullPath(sideRoot, action.RelPath);

        if (Directory.Exists(target))
        {
            DeleteDirectoryKnownChildren(action, sideRoot, target, baseline, log, options, baselinePaths, affected);

            if (DirectoryIsEmpty(target))
            {
                Directory.Delete(target, recursive: false);   // 已知子项删光：只删空壳（非递归，未知内容不会被波及）
                affected.Add(AffectedWrite.Gone(target));
                log.Add($"删除 {SideName(action.Kind)} {action.RelPath}");
                baseline.Remove(action.RelPath);
                return false;
            }

            // 删完已知子项仍有剩余：文件夹保留（旧实现整树递归删除会把里面的自建文件/冲突副本一并带走）
            var leftovers = Directory.EnumerateFileSystemEntries(target).Take(3)
                .Select(p => Path.GetFileName(p)).ToList();
            log.Add($"{action.RelPath} 里有非同步的内容（{string.Join("、", leftovers)}等），文件夹保留");
            baseline.Remove(action.RelPath);
            return true;
        }

        if (File.Exists(target))
        {
            // 删除前存旧版（按动作方向定位所属一侧）；v2.0.0 S2-a：存档失败阻断删除
            var archive = options.History?.Archive(sideRoot, action.RelPath);
            if (archive is { Ok: false })
                throw new IOException($"历史存档失败，为保护旧版本未删除：{archive.Error}");
            MakeWritable(target);
            File.Delete(target);
        }
        // 目标已不存在：幂等成功（可能先前动作已连带删除）；「应当不存在」照常登记进回声清单

        baseline.Remove(action.RelPath);
        log.Add($"删除 {SideName(action.Kind)} {action.RelPath}");
        affected.Add(AffectedWrite.Gone(target));
        return false;
    }

    /// <summary>删除目录里基线已知的子项（由深到浅，文件逐个存历史）。子项通常已由各自的
    /// 删除动作先行处理，这里是保险网；单子项失败不静默——抛出让整个目录动作进重试。</summary>
    private static void DeleteDirectoryKnownChildren(ActionItem action, string sideRoot, string target,
        BaselineRecorder baseline, List<string> log, SyncPassOptions options,
        IReadOnlyCollection<string>? baselinePaths, List<AffectedWrite> affected)
    {
        if (baselinePaths is null || baselinePaths.Count == 0)
            return;   // 无基线视图：目录内全部按未知内容处理（保守保留）
        var prefix = action.RelPath + "/";
        var children = baselinePaths
            .Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Count(ch => ch == '/'));   // 由深到浅：先文件后空目录
        foreach (var child in children)
        {
            var childPath = FullPath(sideRoot, child);
            try
            {
                if (Directory.Exists(childPath))
                {
                    // 只删空壳；非空（含目标自建/冲突副本/排除文件等未知内容）保留该子目录，
                    // 留给外层「文件夹保留」判定——旧实现直接 Directory.Delete 非递归抛 IOException，
                    // 整个父目录删除动作被记失败并退避重跑（v2.0.2）
                    if (!DirectoryIsEmpty(childPath)) continue;
                    Directory.Delete(childPath, recursive: false);
                    affected.Add(AffectedWrite.Gone(childPath));
                    baseline.Remove(child);
                }
                else if (File.Exists(childPath))
                {
                    // v2.0.0 S2-a：子项存档失败不静默——抛出让整个目录动作进重试
                    var archive = options.History?.Archive(sideRoot, child);
                    if (archive is { Ok: false })
                        throw new IOException($"{child} 历史存档失败，为保护旧版本未删除：{archive.Error}");
                    MakeWritable(childPath);
                    File.Delete(childPath);
                    affected.Add(AffectedWrite.Gone(childPath));
                    baseline.Remove(child);
                    log.Add($"删除 {SideName(action.Kind)} {child}");
                }
            }
            catch (Exception ex)
            {
                throw new IOException($"{child} 删除失败：{DescribeFailure(ex)}");
            }
        }
    }

    private static bool DirectoryIsEmpty(string path)
    {
        try { return !Directory.EnumerateFileSystemEntries(path).Any(); }
        catch { return false; }   // 读不了按非空处理（保守保留）
    }

    /// <summary>v2.1 B3：文件内进度事件节流判定（≥100ms 或当前文件拷完时上报）。</summary>
    internal static bool ShouldEmitFileProgress(long currentBytesDone, long currentBytesTotal, TimeSpan sinceLast)
        => currentBytesDone >= currentBytesTotal || sinceLast >= TimeSpan.FromMilliseconds(100);

    // ---------- 工具 ----------

    private static string FullPath(string root, string rel)
        => Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));

    private static bool TargetIsDir(string localRoot, string remoteRoot, ActionItem action)
        => Directory.Exists(action.Kind == ActionKind.DeleteLocal
            ? FullPath(localRoot, action.RelPath)
            : FullPath(remoteRoot, action.RelPath));

    private static void MakeWritable(string path)
    {
        if (File.Exists(path))
        {
            var attr = File.GetAttributes(path);
            if (attr.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) { MakeWritable(path); File.Delete(path); } }
        catch { /* 清理尽力而为 */ }
    }

    private static string KindText(ActionKind kind) => kind switch
    {
        ActionKind.CopyToRemote or ActionKind.CopyToLocal or ActionKind.ConflictLocalWins or ActionKind.ConflictRemoteWins => "复制",
        ActionKind.DeleteLocal or ActionKind.DeleteRemote => "删除",
        ActionKind.RenameLocal or ActionKind.RenameRemote => "重命名",
        _ => kind.ToString(),
    };

    private static string SideName(ActionKind kind) => kind switch
    {
        ActionKind.CopyToRemote or ActionKind.DeleteRemote or ActionKind.RenameRemote => "本地→远程",
        ActionKind.CopyToLocal or ActionKind.DeleteLocal or ActionKind.RenameLocal => "远程→本地",
        _ => kind.ToString(),
    };

    /// <summary>
    /// 基线批量提交器：动作成功只进缓冲，每 500 条/通道收尾/取消/异常时一次事务落库。
    /// 首轮百万文件按逐动作提交 = 百万次事务 fsync，是首轮极慢的主因；批量后进程崩溃至多丢
    /// 最后一批未落库条目，下轮按「新建 + 两端一致」自愈补记，语义与逐条提交等价（契约测试锁定）。
    /// 并行复制下多线程共用一个实例：缓冲/落库全程上锁。
    /// </summary>
    private sealed class BaselineRecorder(IStateStore store)
    {
        private const int FlushEvery = 500;
        private readonly object _gate = new();
        private readonly List<FileEntry> _pendingUpserts = [];
        private readonly List<string> _pendingRemovals = [];

        public void Upsert(FileEntry entry)
        {
            lock (_gate)
            {
                _pendingUpserts.Add(entry);
                if (_pendingUpserts.Count >= FlushEvery) Flush();
            }
        }

        public void Remove(string relPath)
        {
            lock (_gate)
            {
                _pendingRemovals.Add(relPath);
                if (_pendingRemovals.Count >= FlushEvery) Flush();
            }
        }

        public void Flush()
        {
            lock (_gate)
            {
                if (_pendingUpserts.Count > 0)
                {
                    store.Upsert(_pendingUpserts);
                    _pendingUpserts.Clear();
                }
                if (_pendingRemovals.Count > 0)
                {
                    store.Remove(_pendingRemovals);
                    _pendingRemovals.Clear();
                }
            }
        }
    }
}
