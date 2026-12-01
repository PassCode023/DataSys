namespace DataSys.Core.Model;

/// <summary>
/// 扫描时读不出来的目录。它下面的整棵子树本轮「状态未知」：比对时这些路径不复制、不删除、基线不动，
/// 其余目录照常同步；目录恢复可读后下一轮（自动重试或手动「重新扫描同步」）自然补齐。
/// </summary>
/// <param name="RelPath">相对任务根的目录路径（正斜杠，不带末尾分隔符）。</param>
/// <param name="OnLocalSide">true = 本地端读不了；false = 远程端。</param>
/// <param name="Reason">面向用户的原因（已翻译成直白中文，带完整路径）。</param>
public sealed record ScanError(string RelPath, bool OnLocalSide, string Reason);
