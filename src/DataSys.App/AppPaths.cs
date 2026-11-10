namespace DataSys.App;

/// <summary>应用数据目录约定：%APPDATA%\DataSys。</summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DataSys");

    public static string ConfigPath => Path.Combine(Root, "tasks.json");
    public static string StateDir => Path.Combine(Root, "state");
    public static string LogDir => Path.Combine(Root, "logs");
}
