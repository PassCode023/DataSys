using DataSys.Core.Exec;
using DataSys.Core.Model;

namespace DataSys.Core.Runtime;

/// <summary>通道实时进度快照（UI 轮询读取；不可变，整份替换保证线程安全）。空闲后保留最近一轮的计数/字节/起止时间与冲突表。
/// ScanErrors=本轮扫描时读不出来的目录（其下路径未处理、已跳过；恢复可读后的下一轮清空）。</summary>
public sealed record LiveProgress(
    SyncProgressPhase Phase,
    int Total,
    int Done,
    string? CurrentItem,
    IReadOnlyList<string> RecentLog,
    IReadOnlyList<FailedAction> Failures,
    string NextRetryHint = "",
    long BytesDone = 0,
    DateTime? PassStartedUtc = null,
    DateTime? PassEndedUtc = null,
    int ScannedItems = -1,
    int LastScanItems = -1,
    IReadOnlyList<Exec.ConflictResult>? LastConflicts = null,
    IReadOnlyList<string>? LastLog = null,
    IReadOnlyList<Exec.SyncActionRecord>? LastActions = null,
    Exec.CumulativeStats? Totals = null,
    long BytesUp = 0,
    long BytesDown = 0,
    IReadOnlyList<ScanError>? ScanErrors = null,
    IReadOnlyList<string>? UnknownFiles = null,
    long BytesTotal = -1,
    long CurrentBytesDone = -1,
    long CurrentBytesTotal = -1)
{
    /// <summary>非执行阶段的总数（v2.0.1）：全量内容校验的候选文件数——界面显示「已校验 N/M 个文件」
    /// 并估算剩余时间。扫描/常规比对/执行阶段恒为 0。</summary>
    public int PhaseTotal { get; init; }

    public static LiveProgress Empty { get; } = new(SyncProgressPhase.Idle, 0, 0, null, [], []);
}

public enum SyncTaskState
{
    Idle,      // 空闲（含等待触发）
    Syncing,   // 正在执行同步通道
    Paused,    // 已暂停
    Error,     // 根目录不可达等持续错误（仍会按退避重试）
}

/// <summary>一轮通道的可展示摘要（UI/日志用）。</summary>
public sealed record SyncPassSummary(
    DateTime CompletedAtUtc,
    int Copied,
    int Deleted,
    int Conflicts,
    int Renamed,
    int Failed,
    IReadOnlyList<string> LogEntries,
    string? ScanNote = null)
{
    /// <summary>失败数 = 失败动作 + 扫描时读不出来的目录 + 哈希/内容裁决暂时读不了的文件
    /// （三者都要按退避重试，界面上同为「N 项待重试」；v1.9 起未知文件不再只写文件日志——
    /// 那样任务行永远绿箭，用户完全看不见这一轮还有什么没同步）。
    /// ScanNote=扫描说明（v2.0.0 S3：增量通道显示「增量：重扫 N/M 个目录」，全量为 null）。</summary>
    public static SyncPassSummary From(DateTime completedAtUtc, SyncPassResult result)
        => new(completedAtUtc, result.Copied, result.Deleted, result.Conflicts, result.Renamed,
            result.Failures.Count + result.ScanErrors.Count + result.UnknownFiles.Count, result.LogEntries,
            result.ScanNote);
}

/// <summary>任务当前状态快照（UI 轮询用）。Live=通道进行中/最近一轮的实时进度。
/// LastError=最近一次通道级错误的原因（根目录不可达等），成功轮清空。</summary>
public sealed record SyncTaskStatus(
    SyncTaskState State,
    DateTime? LastPassAtUtc,
    SyncPassSummary? LastSummary,
    LiveProgress? Live = null,
    string? LastError = null);

public sealed class PassCompletedEventArgs(SyncPassSummary summary) : EventArgs
{
    public SyncPassSummary Summary { get; } = summary;
}
