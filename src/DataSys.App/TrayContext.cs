using DataSys.App.Resources;
using DataSys.App.UI;
using DataSys.Core.Logging;
using DataSys.Core.Runtime;

namespace DataSys.App;

/// <summary>托盘常驻宿主：编排器生命周期 + NotifyIcon（闪烁/悬停提示/气泡） + 主窗体显隐。</summary>
public sealed class TrayContext : ApplicationContext
{
    private static readonly TimeSpan BalloonThrottle = TimeSpan.FromSeconds(30);

    private readonly SyncOrchestrator _orchestrator;
    private readonly FileSyncLogger _log;
    private readonly NotifyIcon _tray;
    private readonly Mutex _singleInstance;
    private readonly System.Windows.Forms.Timer _blinkTimer = new() { Interval = 500 };
    private MainForm? _mainForm;
    private bool _blinkFrame;
    private DateTime _lastBalloonUtc = DateTime.MinValue;

    public TrayContext()
    {
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\DataSyncSingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("DataSys 已在运行（托盘图标）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Environment.Exit(0);
        }

        Directory.CreateDirectory(AppPaths.Root);
        _log = new FileSyncLogger(AppPaths.LogDir);
        _orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir, _log);

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开管理器", null, (_, _) => ShowMain());
        var autostartItem = new ToolStripMenuItem("开机自启")
        {
            CheckOnClick = true,
            Checked = AutostartManager.IsEnabled(),
        };
        autostartItem.Click += (_, _) =>
        {
            try
            {
                AutostartManager.SetEnabled(autostartItem.Checked);
            }
            catch (Exception ex)
            {
                _log.Error($"设置开机自启失败：{ex.Message}");
                autostartItem.Checked = !autostartItem.Checked;   // 回滚勾选态
                MessageBox.Show($"设置开机自启失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        menu.Items.Add(autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("全部立即同步", null, (_, _) => { foreach (var t in _orchestrator.Tasks) t.TriggerNow(); });
        menu.Items.Add("全部暂停", null, (_, _) => { foreach (var t in _orchestrator.Tasks) t.Pause(); });
        menu.Items.Add("全部恢复", null, (_, _) => { foreach (var t in _orchestrator.Tasks) t.Resume(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add($"关于（v{AppInfo.DisplayVersion}）", null, (_, _) =>
            MessageBox.Show($"DataSys 文件同步 v{AppInfo.DisplayVersion}\n三模式实时同步：双向 / 本地同步（远→本） / 远程同步（本→远）",
                "关于 DataSys", MessageBoxButtons.OK, MessageBoxIcon.Information));
        menu.Items.Add("退出", null, (_, _) => ExitApp());

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.AppIcon(TrayState.Ok),
            Text = "DataSys 文件同步",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowMain();

        // 状态/悬停提示刷新 + 同步中图标闪烁
        var trayTimer = new System.Windows.Forms.Timer { Interval = 500 };
        trayTimer.Tick += (_, _) => RefreshTray();
        trayTimer.Start();

        // 仅失败时气泡告警（节流）——同步过程保持静默，不弹窗打扰；进度看托盘悬停/主窗体/任务栏
        _orchestrator.PassCompleted += (_, e) =>
        {
            var s = e.Summary;
            if (s.Failed == 0) return;
            if (DateTime.UtcNow - _lastBalloonUtc < BalloonThrottle) return;
            _lastBalloonUtc = DateTime.UtcNow;
            ShowBalloon($"{s.Failed} 个动作暂未完成，已自动重试（详情见主窗体）", ToolTipIcon.Warning);
        };

        Application.ThreadException += (_, e) => _log.Error($"UI 异常：{e.Exception.Message}");
        TaskScheduler.UnobservedTaskException += (_, e) => { e.SetObserved(); _log.Error($"后台任务异常：{e.Exception.Message}"); };

        try
        {
            _orchestrator.StartAll();
        }
        catch (Exception ex)
        {
            _log.Error($"启动编排器失败：{ex.Message}");
            MessageBox.Show($"启动同步任务失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        // --tray（开机自启路径）静默进托盘；正常启动展示管理器便于配置
        if (!Environment.GetCommandLineArgs().Contains("--tray"))
            ShowMain();
    }

    private void ShowBalloon(string text, ToolTipIcon icon, string? title = null)
    {
        try
        {
            _tray.BalloonTipTitle = title ?? "DataSys";
            _tray.BalloonTipText = text;
            _tray.ShowBalloonTip(3000);
        }
        catch
        {
            // 气泡失败不影响主流程
        }
    }

    private void ShowMain()
    {
        _mainForm ??= new MainForm(_orchestrator);
        _mainForm.Show();
        _mainForm.WindowState = FormWindowState.Normal;
        _mainForm.Activate();
    }

    private void RefreshTray()
    {
        var tasks = _orchestrator.Tasks;
        var syncingCount = tasks.Count(t => t.Status.State == SyncTaskState.Syncing);
        var hasError = tasks.Any(t => t.Status.State == SyncTaskState.Error);

        // 图标：同步中 → 双帧闪烁；静止 → Ok/Error 语义色
        Icon target;
        if (syncingCount > 0)
        {
            _blinkFrame = !_blinkFrame;
            target = TrayIcons.SyncingFrame(_blinkFrame ? 1 : 0);
        }
        else
        {
            _blinkFrame = false;
            target = TrayIcons.AppIcon(hasError ? TrayState.Error : TrayState.Ok);
        }
        if (!ReferenceEquals(_tray.Icon, target))
            _tray.Icon = target;

        // 悬停提示（≤63 字符限制）：状态 + 同步进度
        _tray.Text = Truncate(BuildTooltip(syncingCount, hasError, tasks));
    }

    private static string BuildTooltip(int syncingCount, bool hasError, IReadOnlyList<SyncTaskRunner> tasks)
    {
        if (syncingCount > 0)
        {
            var (done, total) = tasks
                .Where(t => t.Status.State == SyncTaskState.Syncing && t.Status.Live is { Total: > 0 })
                .Aggregate((0, 0), (acc, t) => (acc.Item1 + t.Status.Live!.Done, acc.Item2 + t.Status.Live!.Total));
            return total > 0
                ? $"DataSys：{syncingCount} 任务同步中（{done}/{total}）"
                : $"DataSys：{syncingCount} 个任务同步中";
        }
        if (hasError)
            return $"DataSys：有任务异常，正在自动重试";
        return $"DataSys：全部空闲（{tasks.Count} 个任务）";
    }

    private static string Truncate(string text) => text.Length <= 63 ? text : text[..63];

    private void ExitApp()
    {
        _tray.Visible = false;
        _mainForm?.Close();
        _orchestrator.Dispose();
        _singleInstance.ReleaseMutex();
        Environment.Exit(0);
    }
}
