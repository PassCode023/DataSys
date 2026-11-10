namespace DataSys.Core.Model;

/// <summary>
/// 文件/目录快照条目。RelPath 为任务根下的相对路径，正斜杠分隔。
/// Hash 为 SHA-256（小写 hex），仅在按需计算/复制时填充，目录与未计算文件为 null。
/// </summary>
public sealed record FileEntry(string RelPath, long Size, DateTime MtimeUtc, bool IsDir, string? Hash = null);
