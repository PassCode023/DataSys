using DataSys.App;
using Microsoft.Win32;

namespace DataSys.Tests;

/// <summary>开机自启管理：HKCU Run 键写入/删除/查询。测试用一次性键名，结束清理。</summary>
public class AutostartManagerTests
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    [Fact]
    public void 启用后IsEnabled为真且命令带tray参数_禁用后清除()
    {
        var valueName = "DataSysTest_" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.False(AutostartManager.IsEnabled(valueName));

            AutostartManager.Enable(valueName);
            Assert.True(AutostartManager.IsEnabled(valueName));

            using (var key = Registry.CurrentUser.OpenSubKey(RunKey)!)
            {
                var command = (string?)key!.GetValue(valueName);
                Assert.NotNull(command);
                Assert.Contains("--tray", command);                       // 自启静默进托盘
                Assert.Contains(".exe", command, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("\"", command);                         // 路径带引号，防空格路径断裂
            }

            AutostartManager.Disable(valueName);
            Assert.False(AutostartManager.IsEnabled(valueName));
        }
        finally
        {
            AutostartManager.Disable(valueName);   // 兜底清理真实注册表
        }
    }

    [Fact]
    public void 默认键名与当前进程路径()
    {
        Assert.Equal("DataSys", AutostartManager.DefaultValueName);
        Assert.EndsWith(".exe", AutostartManager.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(AutostartManager.ExecutablePath));
    }
}
