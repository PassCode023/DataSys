using Microsoft.Win32;

namespace DataSys.App;

/// <summary>
/// 开机自启（用户级，免管理员）：HKCU\Software\Microsoft\Windows\CurrentVersion\Run。
/// 自启命令带 --tray 参数，开机后静默进托盘不弹窗。
/// </summary>
public static class AutostartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "DataSys";

    /// <summary>当前exe完整路径（单文件发布下指向实际可执行文件）。</summary>
    public static string ExecutablePath { get; } =
        Environment.ProcessPath ?? Application.ExecutablePath;

    public static string BuildCommand() => $"\"{ExecutablePath}\" --tray";

    public static bool IsEnabled(string valueName = DefaultValueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(valueName) is string value
               && value.Contains(ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    public static void Enable(string valueName = DefaultValueName)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        key.SetValue(valueName, BuildCommand());
    }

    public static void Disable(string valueName = DefaultValueName)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key.GetValue(valueName) is not null)
            key.DeleteValue(valueName, throwOnMissingValue: false);
    }

    public static void SetEnabled(bool enabled, string valueName = DefaultValueName)
    {
        if (enabled) Enable(valueName); else Disable(valueName);
    }
}
