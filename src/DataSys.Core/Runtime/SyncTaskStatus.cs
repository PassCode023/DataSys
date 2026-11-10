using DataSys.Core.Exec;

namespace DataSys.Core.Runtime;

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

/// <summary>任务当前状态快照（UI 轮询用）。</summary>
public sealed record SyncTaskStatus(SyncTaskState State, DateTime? LastPassAtUtc, SyncPassSummary? LastSummary);

public sealed class PassCompletedEventArgs(SyncPassSummary summary) : EventArgs
{
    public SyncPassSummary Summary { get; } = summary;
}
