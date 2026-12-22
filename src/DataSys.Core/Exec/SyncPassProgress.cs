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
/// Scan 阶段携带 ScannedItems（已扫描条目数，-1=未知）；
/// CurrentItem=Execute 阶段为正在处理的文件；Scan 阶段为正在扫描的目录；Diff 阶段为正在校验的文件；
/// LogLine=刚完成的动作描述；Failure=刚失败的动作与原因；BytesDone=本轮累计完成字节量（-1=未知）；
/// PassStartedUtc/PassEndedUtc=通道起止时刻。UI 用 Progress&lt;T&gt; 跨线程收集。
/// </summary>
public sealed record SyncPassProgress(
    SyncProgressPhase Phase,
    int Total = -1,
    int Done = 0,
    string? Current = null,
    string? LogLine = null,
    FailedAction? Failure = null,
    long BytesDone = -1,
    DateTime? PassStartedUtc = null,
    DateTime? PassEndedUtc = null,
    int ScannedItems = -1,
    long BytesTotal = -1,
    long CurrentBytesDone = -1,
    long CurrentBytesTotal = -1);
