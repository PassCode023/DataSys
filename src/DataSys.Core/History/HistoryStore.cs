namespace DataSys.Core.History;

/// <summary>
/// 历史版本库（批 7 以测试驱动实现）：
/// 被覆盖/删除的文件在动作执行前存入本机集中目录，按「份数 + 天数」双限自动清理。
/// </summary>
public sealed class HistoryStore
{
}
