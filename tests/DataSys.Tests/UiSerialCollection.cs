namespace DataSys.Tests;

/// <summary>
/// 所有会构造真实窗体/写 ui-state.json 的测试类收进同一集合禁并行：
/// 并行时会互踩共享的 DATASYS_HOME 沙盒状态文件（ui-state.json / tasks.json）。
/// </summary>
[CollectionDefinition("ui-serial", DisableParallelization = true)]
public sealed class UiSerialCollection;
