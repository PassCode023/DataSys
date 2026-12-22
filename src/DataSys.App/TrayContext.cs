using DataSys.App.Resources;
using DataSys.App.UI;
using DataSys.Core.Logging;
using DataSys.Core.Runtime;

namespace DataSys.App;

/// <summary>托盘常驻宿主：编排器生命周期 + NotifyIcon（闪烁/悬停提示/气泡） + 主窗体显隐。</summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly SyncOrchestrator _orchestrator;
    private readonly FileSyncLogger _log;
    private readonly TrayCommands _commands;
    private readonly BalloonThrottler _balloon = new();
    private readonly NotifyIcon _tray;
    private readonly SingleInstanceGate _gate;
    private readonly System.Windows.Forms.Timer _blinkTimer = new() { Interval = 500 };
    private MainForm? _mainForm;
    private SyncResultForm? _resultForm;
    private bool _blinkFrame;

    public TrayContext()
    {
        // 单实例门：最多等旧实例退场 5 秒——退出清理需 2~3 秒，期间快速重启自动接管而非报「已运行」
        _gate = new SingleInstanceGate(@"Local\DataSyncSingleInstance");
        if (!_gate.TryAcquire(TimeSpan.FromSeconds(5)))
        {
            MessageBox.Show("DataSys 已在运行（托盘图标）。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Environment.Exit(0);
        }

        Directory.CreateDirectory(AppPaths.Root);
        _log = new FileSyncLogger(AppPaths.LogDir);
        _orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir, _log);
        _commands = new TrayCommands(_log,
            (text, icon, title) => ShowBalloon(text, icon, title),
            msg => MessageBox.Show(msg, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error));

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开管理器", null, (_, _) => ShowMain());
        var autostartItem = new ToolStripMenuItem("开机自启")
        {
            CheckOnClick = true,
            Checked = AutostartManager.IsEnabled(),
        };
        autostartItem.Click += (_, _) => _commands.SetAutostart(autostartItem.Checked, v => autostartItem.Checked = v);
        menu.Items.Add(autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("全部立即同步", null, (_, _) => _commands.SyncNowAll(_orchestrator.Tasks));
        menu.Items.Add("全部暂停", null, (_, _) => _commands.PauseAll(_orchestrator.Tasks));
        menu.Items.Add("全部恢复", null, (_, _) => _commands.ResumeAll(_orchestrator.Tasks));
        menu.Items.Add("同步结果明细", null, (_, _) => ShowResultForm());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add($"关于（v{AppInfo.DisplayVersion}）", null, (_, _) =>
            MessageBox.Show(TrayCommands.AboutText, "关于 DataSys", MessageBoxButtons.OK, MessageBoxIcon.Information));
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

        // 仅失败时气泡告警（节流 + 按失败集合去重，逻辑在 BalloonThrottler）——同步过程保持静默，
        // 不弹窗打扰；进度看托盘悬停/主窗体/任务栏。失败清单没变化就不重复告警；清零后恢复资格。
        _orchestrator.PassCompleted += (_, e) =>
        {
            var failures = _orchestrator.Tasks
                .Select(t => (t.Name, Failed: t.Status.LastSummary?.Failed ?? 0))
                .ToList();
            if (_balloon.ShouldShow(BuildFailureSignature(failures)))
                ShowBalloon($"{failures.Sum(f => f.Failed)} 个动作暂未完成，已自动重试（详情见主窗体）", ToolTipIcon.Warning);
        };

        Application.ThreadException += (_, e) =>
        {
            _log.ErrorC("UI 异常", e.Exception);   // v2.1 B1：带编号 + 完整堆栈
            // v1.8.1：异常必须让用户看见（旧实现只记日志——「编辑」按钮点了没反应这类问题用户毫无线索）
            MessageBox.Show(FailureText.Notice("界面操作出错", e.Exception), "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            _log.ErrorC("后台任务异常", e.Exception);
        };
        // v1.8.1：进程级未处理异常（后台线程崩溃路径）在进程终止前至少留一条日志——
        // 旧实现托盘直接消失且日志里毫无痕迹，外部完全无从排查
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var context = $"进程级未处理异常（{(e.IsTerminating ? "进程即将退出" : "继续运行")}）";
            if (e.ExceptionObject is Exception uex) _log.ErrorC(context, uex);
            else _log.ErrorC($"{context}：{e.ExceptionObject}");
        };

        try
        {
            _orchestrator.StartAll();
        }
        catch (Exception ex)
        {
            _log.ErrorC("启动编排器失败", ex);
            MessageBox.Show(FailureText.Notice("启动同步任务失败", ex), "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        NotifyCorruptedConfig();   // v1.8.1：配置损坏按空配置启动时必须告知用户（旧实现任务全消失却无提示）

        // --tray（开机自启路径）静默进托盘；正常启动展示管理器便于配置
        if (!Environment.GetCommandLineArgs().Contains("--tray"))
            ShowMain();
    }

    /// <summary>配置损坏自愈的用户提示（v1.8.1）：Load 发现损坏会备份 .bad-原件并按空配置启动——
    /// 旧实现任务列表全空却毫无提示，用户以为任务被删了。有备份文件时明确告知去哪找回。
    /// 纯函数定位备份文件，测试锁定；弹窗仅在托盘启动路径触发。</summary>
    internal static string? FindCorruptedConfigBackup(string dataRoot)
    {
        try
        {
            return Directory.GetFiles(dataRoot, "tasks.json.bad-*")
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private void NotifyCorruptedConfig()
    {
        var backup = FindCorruptedConfigBackup(AppPaths.Root);
        if (backup is null) return;
        MessageBox.Show(
            $"任务配置文件损坏，原文件已备份为「{Path.GetFileName(backup)}」，本次按空任务启动。\n" +
            "可以从备份文件找回任务配置（文本文件，可手动改回 tasks.json）。",
            "配置文件已损坏", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
        TrayCommands.ShowAndActivate(_mainForm);
    }

    private void ShowResultForm()
    {
        _resultForm ??= new SyncResultForm(_orchestrator);
        TrayCommands.ShowAndActivate(_resultForm);
    }

    /// <summary>失败集合的签名（按任务名稳定排序）：同一批失败反复重试时签名不变，气泡据此去重。</summary>
    internal static string BuildFailureSignature(IEnumerable<(string Name, int Failed)> failures)
        => string.Join("|", failures
            .Where(f => f.Failed > 0)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => $"{f.Name}={f.Failed}"));

    private void RefreshTray()
    {
        var tasks = _orchestrator.Tasks;
        var syncingCount = tasks.Count(t => t.Status.State == SyncTaskState.Syncing);
        var hasError = tasks.Any(t => t.Status.State == SyncTaskState.Error);
        // 待重试（上轮有失败动作/读不出来的目录）：任务列表橙色「N 项待重试」，托盘提示必须同口径，
        // 否则任务行橙色而托盘说「全部空闲」（v1.7.6）
        var pendingTasks = tasks.Count(t => (t.Status.LastSummary?.Failed ?? 0) > 0);
        var pendingItems = tasks.Sum(t => t.Status.LastSummary?.Failed ?? 0);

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
        var (done, total) = tasks
            .Where(t => t.Status.State == SyncTaskState.Syncing && t.Status.Live is { Total: > 0 })
            .Aggregate((0, 0), (acc, t) => (acc.Item1 + t.Status.Live!.Done, acc.Item2 + t.Status.Live!.Total));
        _tray.Text = Truncate(BuildTooltip(syncingCount, hasError, pendingTasks, pendingItems, done, total, tasks.Count));
    }

    internal static string BuildTooltip(int syncingCount, bool hasError,
        int pendingRetryTasks, int pendingRetryItems, int done, int total, int taskCount)
    {
        if (syncingCount > 0)
        {
            return total > 0
                ? $"DataSys：{syncingCount} 任务同步中（{done}/{total}）"
                : $"DataSys：{syncingCount} 个任务同步中";
        }
        if (hasError)
            return $"DataSys：有任务异常，正在自动重试";
        if (pendingRetryTasks > 0)
            return $"DataSys：{pendingRetryTasks} 个任务有 {pendingRetryItems} 项待重试";
        return $"DataSys：全部空闲（{taskCount} 个任务）";
    }

    private static string Truncate(string text) => text.Length <= 63 ? text : text[..63];

    private void ExitApp()
    {
        // 单实例门最后释放且在编排器之后（ExitSequence 有测试锁定顺序）：新实例可立即接管，无需等 2~3 秒
        TrayCommands.ExitSequence(() => _tray.Visible = false, () => _mainForm?.Close(),
            () => _orchestrator.Dispose(), () => _gate.Dispose());
        Environment.Exit(0);
    }
}
