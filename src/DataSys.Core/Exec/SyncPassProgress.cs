using DataSys.Core.Model;

namespace DataSys.Core.Exec;

public enum SyncProgressPhase
{
    Idle,
    Scan,
    Diff,
    Execute,
}

/// <summary>
/// 同步通道进度事件（逐动作粒度）。Phase=当前阶段；Execute 阶段携带 Total/Done/当前项；
/// LogLine=刚完成的动作描述；Failure=刚失败的动作与原因。UI 用 Progress&lt;T&gt; 跨线程收集。
/// </summary>
public sealed record SyncPassProgress(
    SyncProgressPhase Phase,
    int Total = -1,
    int Done = 0,
    string? Current = null,
    string? LogLine = null,
    FailedAction? Failure = null);
