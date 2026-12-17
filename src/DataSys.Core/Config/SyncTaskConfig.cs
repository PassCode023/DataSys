using DataSys.Core.Exec;
using DataSys.Core.Model;

namespace DataSys.Core.Config;

/// <summary>单个同步任务的配置。</summary>
public sealed record SyncTaskConfig(
    string Name,
    SyncMode Mode,
    string LocalPath,
    string RemotePath)
{
    public bool Enabled { get; init; } = true;

    /// <summary>排除通配符（见 ExcludeMatcher 口径）。默认排除引擎临时文件与冲突副本。</summary>
    public string[] ExcludePatterns { get; init; } = SyncExecutor.DefaultExclusions;

    /// <summary>文件变动后的静默期（防抖），静默期满才跑一轮通道。</summary>
    public int DebounceMs { get; init; } = 1000;

    /// <summary>周期对账间隔（兜底，网盘映射盘符可能收不到变更通知）。最小 1 秒。</summary>
    public int PollIntervalSec { get; init; } = 30;

    /// <summary>同步限速（KB/秒）。0 = 不限速。限制的是文件复制的传输速率。</summary>
    public long SpeedLimitKBps { get; init; } = 0;

    /// <summary>复制完成后回读目标校验哈希（防传输损坏）。默认开。</summary>
    public bool VerifyAfterCopy { get; init; } = true;

    /// <summary>历史版本管理：覆盖/删除前把旧版存入本机历史库。默认开。</summary>
    public bool EnableHistory { get; init; } = true;

    /// <summary>每个文件最多保留的历史版本份数。</summary>
    public int HistoryMaxVersions { get; init; } = 10;

    /// <summary>历史版本最大保留天数。</summary>
    public int HistoryRetentionDays { get; init; } = 90;

    /// <summary>历史库总量上限（MB，本任务全部版本合计）。超限从最旧的开始删，每个文件至少保留 1 份。
    /// 0 = 不限。默认 2048（v2.0.0 S2-b）。</summary>
    public int HistoryMaxMB { get; init; } = 2048;

    /// <summary>增量同步（v2.0.0 S3，实验性）：事件触发的通道只重扫有变动的文件夹，周期对账/手动仍是全量。
    /// 默认关——大目录用户显式开启试用，稳定后再默认开。</summary>
    public bool IncrementalSync { get; init; } = false;
}
