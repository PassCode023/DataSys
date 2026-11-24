using DataSys.Core.Exec;

namespace DataSys.Core.Runtime;

/// <summary>通道实时进度快照（UI 轮询读取；不可变，整份替换保证线程安全）。空闲后保留最近一轮的计数/字节/起止时间与冲突表。</summary>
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
    long BytesDown = 0)
{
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
    IReadOnlyList<string> LogEntries)
{
    public static SyncPassSummary From(DateTime completedAtUtc, SyncPassResult result)
        => new(completedAtUtc, result.Copied, result.Deleted, result.Conflicts, result.Renamed,
            result.Failures.Count, result.LogEntries);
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
