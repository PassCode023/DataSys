using DataSys.App.UI;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.App;

/// <summary>托盘菜单命令的处理逻辑（v2.0.0 S1-c 从 TrayContext 提取）：协作者从构造函数注入，
/// 测试用记录器代替真实弹窗与注册表。TrayContext 仍负责菜单构建、图标刷新与窗体生命周期。</summary>
internal sealed class TrayCommands
{
    private readonly ISyncLogger _log;
    private readonly Action<string, ToolTipIcon, string?> _showBalloon;
    private readonly Action<string> _showErrorBox;
    private readonly Action<bool> _setAutostart;

    public TrayCommands(ISyncLogger log,
        Action<string, ToolTipIcon, string?> showBalloon,
        Action<string> showErrorBox,
        Action<bool>? setAutostart = null)
    {
        _log = log;
        _showBalloon = showBalloon;
        _showErrorBox = showErrorBox;
        _setAutostart = setAutostart ?? (v => AutostartManager.SetEnabled(v));
    }

    /// <summary>开机自启开关：先按目标态勾选，失败回滚勾选并弹窗（日志保留原始异常）。</summary>
    public void SetAutostart(bool desired, Action<bool> setChecked)
    {
        setChecked(desired);
        try
        {
            _setAutostart(desired);
        }
        catch (Exception ex)
        {
            _log.Error($"设置开机自启失败：{ex.Message}");
            setChecked(!desired);
            _showErrorBox(FailureText.Notice("设置开机自启失败", ex));
        }
    }

    /// <summary>全部立即同步：暂停中的任务被 TryTriggerNow 拒绝，气泡告知先恢复（与主窗体同口径）。</summary>
    public void SyncNowAll(IEnumerable<SyncTaskRunner> runners)
    {
        var pausedCount = runners.Count(t => !t.TryTriggerNow() && t.Status.State == SyncTaskState.Paused);
        if (pausedCount > 0)
            _showBalloon(BuildSyncNowPausedHint(pausedCount), ToolTipIcon.Warning, null);
    }

    public void PauseAll(IEnumerable<SyncTaskRunner> runners) { foreach (var t in runners) t.Pause(); }
    public void ResumeAll(IEnumerable<SyncTaskRunner> runners) { foreach (var t in runners) t.Resume(); }

    /// <summary>全部立即同步被暂停任务拒绝时的气泡文案（纯函数，测试锁定）。</summary>
    internal static string BuildSyncNowPausedHint(int pausedCount)
        => $"{pausedCount} 个任务已暂停，请先「全部恢复」后再立即同步";

    /// <summary>退出序列（TrayContext.ExitApp 调用后接 Environment.Exit）：单实例门最后释放，
    /// 且在编排器之后——新实例可立即接管。</summary>
    internal static void ExitSequence(Action hideTray, Action closeMain, Action disposeOrchestrator, Action disposeGate)
    {
        hideTray();
        closeMain();
        disposeOrchestrator();
        disposeGate();
    }

    /// <summary>「打开管理器」「同步结果明细」两个菜单项的公共动作。</summary>
    internal static void ShowAndActivate(Form form)
    {
        form.Show();
        form.WindowState = FormWindowState.Normal;
        form.Activate();
    }

    internal static string AboutText
        => $"DataSys 文件同步 v{AppInfo.DisplayVersion}\n三模式实时同步：双向 / 本地同步（远→本） / 远程同步（本→远）";
}
