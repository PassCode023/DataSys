namespace DataSys.App;

/// <summary>
/// 应用数据目录约定：%APPDATA%\DataSys。
/// 设 DATASYS_HOME 环境变量可整体重定向（本机实测/E2E 沙盒隔离用，不碰用户真实数据）。
/// </summary>
public static class AppPaths
{
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("DATASYS_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DataSys");

    public static string ConfigPath => Path.Combine(Root, "tasks.json");
    public static string StateDir => Path.Combine(Root, "state");
    public static string LogDir => Path.Combine(Root, "logs");
}
