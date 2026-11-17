using System.Reflection;

namespace DataSys.App;

/// <summary>程序版本信息（标题栏/托盘关于/文件属性同源，来自 csproj 的 Version）。</summary>
public static class AppInfo
{
    public static string DisplayVersion { get; } =
        (Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0)).ToString(3);
}
