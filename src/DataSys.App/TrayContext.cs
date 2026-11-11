using DataSys.App.Resources;
using DataSys.App.UI;
using DataSys.Core.Logging;
using DataSys.Core.Runtime;

namespace DataSys.App;

/// <summary>托盘常驻宿主：编排器生命周期 + NotifyIcon + 主窗体显隐。</summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly SyncOrchestrator _orchestrator;
    private readonly FileSyncLogger _log;
    private readonly NotifyIcon _tray;
    private readonly Mutex _singleInstance;
    private MainForm? _mainForm;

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
        menu.Items.Add("退出", null, (_, _) => ExitApp());

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.AppIcon(TrayState.Ok),
            Text = "DataSys 文件同步",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowMain();

        // 托盘状态随任务刷新
        var trayTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        trayTimer.Tick += (_, _) => RefreshTray();
        trayTimer.Start();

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
        var state = tasks.Any(t => t.Status.State == SyncTaskState.Error) ? TrayState.Error
            : tasks.Any(t => t.Status.State == SyncTaskState.Syncing) ? TrayState.Syncing
            : TrayState.Ok;
        var icon = TrayIcons.AppIcon(state);
        if (!ReferenceEquals(_tray.Icon, icon))
            _tray.Icon = icon;
        var syncing = tasks.Count(t => t.Status.State == SyncTaskState.Syncing);
        _tray.Text = syncing > 0 ? $"DataSys 同步中（{syncing}）" : "DataSys 文件同步";
    }

    private void ExitApp()
    {
        _tray.Visible = false;
        _mainForm?.Close();
        _orchestrator.Dispose();
        _singleInstance.ReleaseMutex();
        Environment.Exit(0);
    }
}
