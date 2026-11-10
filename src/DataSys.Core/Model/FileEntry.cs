namespace DataSys.Core.Model;

/// <summary>文件/目录快照条目。RelPath 为任务根下的相对路径，正斜杠分隔。</summary>
public sealed record FileEntry(string RelPath, long Size, DateTime MtimeUtc, bool IsDir);
