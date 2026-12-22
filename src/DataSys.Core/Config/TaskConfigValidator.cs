namespace DataSys.Core.Config;

/// <summary>
/// 任务配置校验与归一化（v2.0.2）：此前路径相同/嵌套、空路径、数值越界只在编辑对话框里拦，
/// 手写或损坏的 tasks.json 直接进引擎——空/非法路径会让 Path.GetFullPath 抛异常打断其余任务启动，
/// 负保留天数会让历史归档刚存入就被清理。校验与夹取下沉到 Core：编排器启动/重载配置时统一过一遍，
/// 界面入口也复用同一套判定（不再各写一份）。
/// </summary>
public static class TaskConfigValidator
{
    // 与任务编辑对话框 NumericUpDown 的范围一致（手写配置夹取到同一口径）
    public const int MinDebounceMs = 100, MaxDebounceMs = 60_000;
    public const int MinPollIntervalSec = 1, MaxPollIntervalSec = 3600;
    public const long MinSpeedLimitKBps = 0, MaxSpeedLimitKBps = 1_048_576;
    public const int MinHistoryMaxVersions = 1, MaxHistoryMaxVersions = 1000;
    public const int MinHistoryRetentionDays = 1, MaxHistoryRetentionDays = 3650;
    public const int MinHistoryMaxMB = 0, MaxHistoryMaxMB = 1_000_000;

    /// <summary>返回 null = 配置可用于启动；否则是面向用户的原因（不含任务名，调用方拼上）。</summary>
    public static string? Validate(SyncTaskConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Name)) return "任务名不能为空。";
        if (string.IsNullOrWhiteSpace(config.LocalPath)) return "本地路径不能为空。";
        if (string.IsNullOrWhiteSpace(config.RemotePath)) return "远程路径不能为空。";
        return ValidatePathPair(config.LocalPath.Trim(), config.RemotePath.Trim());
    }

    /// <summary>本地/远程路径配对校验：两者相同或互相嵌套（含一个是另一个的子目录、以及一方是盘符根）
    /// 时同步永不收敛/语义未定义，直接拦截。返回 null = 通过。</summary>
    public static string? ValidatePathPair(string localPath, string remotePath)
    {
        string norm;
        try
        {
            norm = Path.GetFullPath(localPath).TrimEnd('\\', '/');
            var remote = Path.GetFullPath(remotePath).TrimEnd('\\', '/');
            if (string.Equals(norm, remote, StringComparison.OrdinalIgnoreCase))
                return "本地路径与远程路径不能相同，请选择两个不同的目录。";
            if (remote.StartsWith(norm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || norm.StartsWith(remote + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return "本地路径与远程路径互相嵌套（一个是另一个的子目录），同步无法收敛，请选择两个独立的目录。";
            return null;
        }
        catch (Exception)
        {
            return "路径格式无效，请检查本地与远程路径。";
        }
    }

    /// <summary>数值夹取到界面范围、名称/路径去首尾空白、排除规则为空引用时回退默认规则；其余字段原样。</summary>
    public static SyncTaskConfig Normalize(SyncTaskConfig config) => config with
    {
        Name = (config.Name ?? "").Trim(),
        LocalPath = (config.LocalPath ?? "").Trim(),
        RemotePath = (config.RemotePath ?? "").Trim(),
        ExcludePatterns = config.ExcludePatterns ?? Exec.SyncExecutor.DefaultExclusions,
        DebounceMs = Math.Clamp(config.DebounceMs, MinDebounceMs, MaxDebounceMs),
        PollIntervalSec = Math.Clamp(config.PollIntervalSec, MinPollIntervalSec, MaxPollIntervalSec),
        SpeedLimitKBps = Math.Clamp(config.SpeedLimitKBps, MinSpeedLimitKBps, MaxSpeedLimitKBps),
        HistoryMaxVersions = Math.Clamp(config.HistoryMaxVersions, MinHistoryMaxVersions, MaxHistoryMaxVersions),
        HistoryRetentionDays = Math.Clamp(config.HistoryRetentionDays, MinHistoryRetentionDays, MaxHistoryRetentionDays),
        HistoryMaxMB = Math.Clamp(config.HistoryMaxMB, MinHistoryMaxMB, MaxHistoryMaxMB),
    };
}
