namespace DataSys.App;

/// <summary>程序版本信息（标题栏/托盘关于/文件属性同源，来自 csproj 的 Version）。</summary>
public static class AppInfo
{
    // 取程序自身的程序集，而不是「入口程序集」：被测试宿主加载时入口程序集是宿主，
    // 标题栏会显示成宿主的版本号
    public static string DisplayVersion { get; } =
        (typeof(AppInfo).Assembly.GetName().Version ?? new Version(1, 0, 0)).ToString(3);
}
