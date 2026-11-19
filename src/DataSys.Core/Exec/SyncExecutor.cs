using DataSys.Core.Hashing;
using DataSys.Core.Model;
using DataSys.Core.State;

namespace DataSys.Core.Exec;

/// <summary>单条动作执行失败信息。</summary>
public sealed record FailedAction(ActionItem Action, string Reason);

/// <summary>一次同步通道的执行结果。AffectedFiles=本轮成功写入/删除的对端绝对路径（供回声抑制）；ScannedEntries=本轮两端扫描到的条目总数（-1=未知）。</summary>
public sealed record SyncPassResult(
    int Copied,
    int Deleted,
    int Conflicts,
    int Renamed,
    IReadOnlyList<FailedAction> Failures,
    IReadOnlyList<string> LogEntries,
    IReadOnlyList<string>? AffectedFiles = null,
    int ScannedEntries = -1,
    IReadOnlyList<ConflictResult> ConflictDetails = null!,
    IReadOnlyList<SyncActionRecord> Actions = null!,
    long UpBytes = 0,
    long DownBytes = 0);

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
/// </summary>
public static class SyncExecutor
{
    public const string TmpSuffix = ".datasync-tmp";

    /// <summary>默认排除规则：引擎自身的临时文件与冲突副本（可被任务配置覆盖）。</summary>
    public static readonly string[] DefaultExclusions = [$"*{TmpSuffix}", "*.conflict-*"];

    public static SyncPassResult Execute(IReadOnlyList<ActionItem> actions,
        string localRoot, string remoteRoot, IStateStore store, SyncPassOptions? options = null)
    {
        options ??= new SyncPassOptions();
        int copied = 0, deleted = 0, renamed = 0;
        var conflictResults = new List<ConflictResult>();
        var records = new List<SyncActionRecord>();
        var failures = new List<FailedAction>();
        var log = new List<string>();
        var affected = new List<string>();   // 本轮成功写入/删除的对端路径（回声抑制用）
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

        void Report(string? current = null, string? logLine = null, FailedAction? failure = null)
            => progress?.Report(new SyncPassProgress(SyncProgressPhase.Execute, total, done, current, logLine,
                failure, bytesDone, startedUtc));

        void ReportEnd()
            => progress?.Report(new SyncPassProgress(SyncProgressPhase.Execute, total, done, null,
                null, null, bytesDone, startedUtc, DateTime.UtcNow));   // LogLine 不带：成功事件已报过，避免双重记账

        // 复制/冲突/重命名动作按原顺序执行；删除动作统一排后（目录删除再排最后、由深到浅）。
        // 单次线性分流——不得用 List.Contains 逐条筛（O(N×D)，整树删除会卡死）
        var deletes = new List<ActionItem>();
        var nonDeletes = new List<ActionItem>(actions.Count);
        foreach (var action in actions)
        {
            if (action.Kind is ActionKind.DeleteLocal or ActionKind.DeleteRemote)
                deletes.Add(action);
            else
                nonDeletes.Add(action);
        }

        try
        {
            foreach (var action in nonDeletes)
            {
                options.Cancel.ThrowIfCancellationRequested();   // 动作边界检查点：取消后已完成动作保持落位，未开始的不执行
                Report(current: $"[{SideName(action.Kind)}] {action.RelPath}");
                try
                {
                    switch (action.Kind)
                    {
                        case ActionKind.CopyToRemote:
                            Copy(localRoot, remoteRoot, action, baseline, log, options, pacer);
                            if (!action.Source!.IsDir)
                            {
                                copied++;   // 目录创建不计入复制数
                                var len = new FileInfo(FullPath(localRoot, action.RelPath)).Length;
                                bytesDone += len;
                                upBytes += len;
                                records.Add(new SyncActionRecord(DateTime.UtcNow, "复制", "本地→远程", action.RelPath, len, true, null, Summary: "复制到远程"));
                            }
                            affected.Add(FullPath(remoteRoot, action.RelPath));
                            break;
                        case ActionKind.CopyToLocal:
                            Copy(remoteRoot, localRoot, action, baseline, log, options, pacer);
                            if (!action.Source!.IsDir)
                            {
                                copied++;
                                var len = new FileInfo(FullPath(remoteRoot, action.RelPath)).Length;
                                bytesDone += len;
                                downBytes += len;
                                records.Add(new SyncActionRecord(DateTime.UtcNow, "复制", "远程→本地", action.RelPath, len, true, null, Summary: "复制到本地"));
                            }
                            affected.Add(FullPath(localRoot, action.RelPath));
                            break;
                        case ActionKind.ConflictLocalWins:
                            {
                                var c = ResolveConflict(localRoot, remoteRoot, "本地", "远程", action, baseline, log, options, pacer);
                                conflictResults.Add(c);
                                records.Add(new SyncActionRecord(DateTime.UtcNow, "冲突", "本地→远程", c.RelPath, 0, true, c.ConflictCopy, Summary: "解决冲突：采用了本地的版本"));
                                if (c.ConflictCopy is not null)
                                    affected.Add(FullPath(remoteRoot, c.ConflictCopy));   // 副本创建事件同样纳入回声抑制
                                break;
                            }
                        case ActionKind.ConflictRemoteWins:
                            {
                                var c = ResolveConflict(remoteRoot, localRoot, "远程", "本地", action, baseline, log, options, pacer);
                                conflictResults.Add(c);
                                records.Add(new SyncActionRecord(DateTime.UtcNow, "冲突", "远程→本地", c.RelPath, 0, true, c.ConflictCopy, Summary: "解决冲突：采用了远程的版本"));
                                if (c.ConflictCopy is not null)
                                    affected.Add(FullPath(localRoot, c.ConflictCopy));
                                break;
                            }
                        case ActionKind.RenameRemote:
                            Rename(remoteRoot, action, baseline, log);
                            renamed++;
                            records.Add(new SyncActionRecord(DateTime.UtcNow, "重命名", "本地→远程", $"{action.RelPath} → {action.ToPath}", 0, true, null, Summary: "重命名远程的文件"));
                            affected.Add(FullPath(remoteRoot, action.ToPath!));
                            break;
                        case ActionKind.RenameLocal:
                            Rename(localRoot, action, baseline, log);
                            renamed++;
                            records.Add(new SyncActionRecord(DateTime.UtcNow, "重命名", "远程→本地", $"{action.RelPath} → {action.ToPath}", 0, true, null, Summary: "重命名本地的文件"));
                            affected.Add(FullPath(localRoot, action.ToPath!));
                            break;
                        case ActionKind.MarkSynced:
                            baseline.Upsert(action.Source!);   // 仅补记基线，无文件操作
                            log.Add($"已一致 {action.RelPath}（内容相同，无需复制）");   // 必须留日志行：Execute 末尾取 log[^1] 上报
                            break;
                    }
                    done++;
                    Report(logLine: log[^1]);
                }
                catch (OperationCanceledException)
                {
                    throw;   // 取消不是失败：向上传播给通道收尾，不进失败清单/重试
                }
                catch (Exception ex)
                {
                    var failed = new FailedAction(action, ex.Message);
                    failures.Add(failed);
                    log.Add($"失败 {KindText(action.Kind)}（{SideName(action.Kind)}）{action.RelPath}：{ex.Message}");
                    records.Add(new SyncActionRecord(DateTime.UtcNow, KindText(action.Kind), SideName(action.Kind), action.RelPath, 0, false, ex.Message, Summary: $"{KindText(action.Kind)}（{SideName(action.Kind)}，未完成）"));
                    Report(logLine: log[^1], failure: failed);
                }
            }

            // 目录删除放到最后、由深到浅，保证先删内容再删空壳
            foreach (var action in deletes
                         .OrderBy(a => TargetIsDir(localRoot, remoteRoot, a) ? 1 : 0)
                         .ThenByDescending(a => a.RelPath.Count(c => c == '/')))
            {
                options.Cancel.ThrowIfCancellationRequested();
                Report(current: $"[{SideName(action.Kind)}] {action.RelPath}");
                try
                {
                    Delete(localRoot, remoteRoot, action, baseline, log, options);
                    done++;
                    Report(logLine: log[^1]);
                    deleted++;
                    records.Add(new SyncActionRecord(DateTime.UtcNow, "删除", SideName(action.Kind), action.RelPath, 0, true, null, Summary: SideName(action.Kind) == "本地→远程" ? "删除了远程的文件" : "删除了本地的文件"));
                    affected.Add(FullPath(
                        action.Kind == ActionKind.DeleteLocal ? localRoot : remoteRoot, action.RelPath));
                }
                catch (OperationCanceledException)
                {
                    throw;   // 取消不是失败：向上传播给通道收尾，不进失败清单/重试
                }
                catch (Exception ex)
                {
                    var failed = new FailedAction(action, ex.Message);
                    failures.Add(failed);
                    log.Add($"失败 删除（{SideName(action.Kind)}）{action.RelPath}：{ex.Message}");
                    records.Add(new SyncActionRecord(DateTime.UtcNow, "删除", SideName(action.Kind), action.RelPath, 0, false, ex.Message, Summary: $"删除（{SideName(action.Kind)}，未完成）"));
                    Report(logLine: log[^1], failure: failed);
                }
            }

            ReportEnd();   // 末事件带通道结束时刻，供 UI 计算耗时/速度
        }
        finally
        {
            baseline.Flush();   // 收尾/取消/异常统一落库：已完成动作的基线必须完整（契约测试锁定）
        }

        return new SyncPassResult(copied, deleted, conflictResults.Count, renamed, failures, log, affected)
        {
            ScannedEntries = -1,
            ConflictDetails = conflictResults,
            Actions = records,
            UpBytes = upBytes,
            DownBytes = downBytes,
        };
    }

    // ---------- 重命名 ----------

    /// <summary>在指定一侧把 RelPath 移动为 ToPath（源端已改名，对端跟着移动；Move 保留内容与时间戳）。</summary>
    private static void Rename(string sideRoot, ActionItem action, BaselineRecorder baseline, List<string> log)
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
            Directory.Delete(newPath, recursive: true);
        if (File.Exists(newPath))
        {
            MakeWritable(newPath);
            File.Delete(newPath);   // 目标名被占 → 源端权威覆盖
        }
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);

        File.Move(oldPath, newPath);
        File.SetLastWriteTimeUtc(newPath, action.Source!.MtimeUtc);   // 与基线/源端严格一致（真实配对场景本就相同）

        baseline.Remove(action.RelPath);
        baseline.Upsert(action.Source! with { RelPath = action.ToPath! });
        log.Add($"重命名 {SideName(action.Kind)} {action.RelPath} → {action.ToPath}");
    }

    // ---------- 复制 ----------

    private static void Copy(string srcRoot, string dstRoot, ActionItem action, BaselineRecorder baseline,
        List<string> log, SyncPassOptions options, BandwidthPacer? pacer)
    {
        var rel = action.RelPath;
        var src = FullPath(srcRoot, rel);
        var dst = FullPath(dstRoot, rel);

        if (action.Source!.IsDir)
        {
            Directory.CreateDirectory(dst);
            baseline.Upsert(new FileEntry(rel, 0, Directory.GetLastWriteTimeUtc(dst), IsDir: true));
            log.Add($"目录 {SideName(action.Kind)} {rel}");
            return;
        }

        if (Directory.Exists(dst))
            Directory.Delete(dst, recursive: true);          // 目标处是同名目录 → 让位（类型冲突场景）
        if (File.Exists(dst))
            options.History?.Archive(dstRoot, rel);          // 覆盖前存旧版
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

        var srcInfo = new FileInfo(src);
        var tmp = dst + TmpSuffix;
        string sourceHash;
        try
        {
            using (var inStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var outStream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // 边拷边算源端 SHA-256（不产生额外读取）
                using var sha = System.Security.Cryptography.SHA256.Create();
                var buffer = new byte[1024 * 1024];
                int read;
                while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, buffer, 0);
                    outStream.Write(buffer, 0, read);
                    pacer?.WaitPermitted(read);   // 限速：按配额休眠补齐
                }
                sha.TransformFinalBlock([], 0, 0);
                sourceHash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
            }

            // 复制后校验：回读目标临时文件比对哈希，防传输/网盘写损坏
            if (options.VerifyAfterCopy)
            {
                var writtenHash = FileHasher.HashFile(tmp);
                if (writtenHash != sourceHash)
                    throw new IOException($"复制校验失败：目标哈希 {writtenHash ?? "<读取失败>"} ≠ 源哈希 {sourceHash}");
            }

            MakeWritable(dst);                                // 目标可能是只读文件（网盘常见）
            File.Move(tmp, dst, overwrite: true);
            File.SetLastWriteTimeUtc(dst, srcInfo.LastWriteTimeUtc);
        }
        catch
        {
            TryDeleteFile(tmp);                               // 不留半个临时文件
            throw;
        }

        baseline.Upsert(new FileEntry(rel, srcInfo.Length, srcInfo.LastWriteTimeUtc, IsDir: false, Hash: sourceHash));
        log.Add($"复制 {SideName(action.Kind)} {rel}（{srcInfo.Length} B）");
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
            options.History?.Archive(loserRoot, rel);         // 败方旧版进历史库
            var conflictPath = ConflictPath(loserPath);
            File.Move(loserPath, conflictPath);
            conflictName = Path.GetFileName(conflictPath);
        }
        else if (Directory.Exists(loserPath))
        {
            Directory.Delete(loserPath, recursive: true);     // 理论上不会出现（比对器已按类型分流），防御处理
        }

        // 复用普通复制把保留版本落到被替换一侧（方向按冲突种类还原，不依赖目录名）
        var copyAction = action.Kind == ActionKind.ConflictLocalWins
            ? action with { Kind = ActionKind.CopyToRemote }
            : action with { Kind = ActionKind.CopyToLocal };
        Copy(winnerRoot, loserRoot, copyAction, baseline, log, options, pacer);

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

    // ---------- 删除 ----------

    private static void Delete(string localRoot, string remoteRoot, ActionItem action,
        BaselineRecorder baseline, List<string> log, SyncPassOptions options)
    {
        var target = action.Kind == ActionKind.DeleteLocal
            ? FullPath(localRoot, action.RelPath)
            : FullPath(remoteRoot, action.RelPath);

        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }
        else if (File.Exists(target))
        {
            // 删除前存旧版（按动作方向定位所属一侧）
            options.History?.Archive(action.Kind == ActionKind.DeleteLocal ? localRoot : remoteRoot, action.RelPath);
            MakeWritable(target);
            File.Delete(target);
        }
        // 目标已不存在：幂等成功（可能先前动作已连带删除）

        baseline.Remove(action.RelPath);
        log.Add($"删除 {SideName(action.Kind)} {action.RelPath}");
    }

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
    /// </summary>
    private sealed class BaselineRecorder(IStateStore store)
    {
        private const int FlushEvery = 500;
        private readonly List<FileEntry> _pendingUpserts = [];
        private readonly List<string> _pendingRemovals = [];

        public void Upsert(FileEntry entry)
        {
            _pendingUpserts.Add(entry);
            if (_pendingUpserts.Count >= FlushEvery) Flush();
        }

        public void Remove(string relPath)
        {
            _pendingRemovals.Add(relPath);
            if (_pendingRemovals.Count >= FlushEvery) Flush();
        }

        public void Flush()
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
