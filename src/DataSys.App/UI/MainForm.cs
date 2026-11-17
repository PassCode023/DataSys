using DataSys.App.Resources;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.App.UI;

/// <summary>任务管理主窗体：任务列表 + 操作按钮 + 状态栏。全部 Dock 布局，杜绝控件重叠。</summary>
public sealed class MainForm : Form
{
    private readonly SyncOrchestrator? _orchestrator;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 1000 };

    private readonly ListView _list = new();
    private readonly Button _btnAdd = new() { Text = "新增", AutoSize = true };
    private readonly Button _btnEdit = new() { Text = "编辑", AutoSize = true };
    private readonly Button _btnDelete = new() { Text = "删除", AutoSize = true };
    private readonly Button _btnSyncNow = new() { Text = "立即同步", AutoSize = true };
    private readonly Button _btnPauseResume = new() { Text = "暂停", AutoSize = true };
    private readonly Button _btnLog = new() { Text = "查看日志", AutoSize = true };
    private readonly CheckBox _autostart = new()
    {
        Text = "开机自启",
        AutoSize = true,
        Checked = AutostartManager.IsEnabled(),
        Margin = new Padding(12, 9, 3, 3),
    };
    private readonly ToolStripStatusLabel _statusLabel = new("就绪");
    private readonly Label _detailHeader = new()
    {
        Text = "勾选上方任务查看实时进度",
        AutoSize = false,
        Height = 26,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 4, 0, 0),
    };
    private readonly ProgressBar _detailBar = new() { Dock = DockStyle.Top, Height = 16, Visible = false };
    private readonly Label _detailCurrent = new()
    {
        Text = "",
        AutoSize = false,
        Height = 24,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 2, 0, 0),
        ForeColor = SystemColors.GrayText,
    };
    private readonly TextBox _detailLog = new()
    {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Vertical,
        Font = new Font("Consolas", 9F),
        Height = 90,
    };
    private readonly TextBox _detailFailures = new()
    {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Vertical,
        Font = new Font("Consolas", 9F),
        ForeColor = Color.Firebrick,
        Height = 70,
    };

    public MainForm(SyncOrchestrator? orchestrator = null)
    {
        _orchestrator = orchestrator;

        Text = $"DataSys 文件同步 v{AppInfo.DisplayVersion}";
        MinimumSize = new Size(760, 640);
        Size = new Size(960, 780);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = TrayIcons.WindowIcon();   // 与 exe 图标同源（淡蓝双向箭头）

        // 顶部工具条
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = false,
            Padding = new Padding(8),
        };
        toolbar.Controls.AddRange([_btnAdd, _btnEdit, _btnDelete, _btnSyncNow, _btnPauseResume, _btnLog, _autostart]);

        // 任务列表（复选框勾选 = 选定任务，详情面板跟随勾选项）
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.HideSelection = true;
        _list.MultiSelect = false;
        _list.CheckBoxes = true;
        _list.Columns.AddRange([
            new ColumnHeader { Text = "任务名", Width = 120 },
            new ColumnHeader { Text = "模式", Width = 130 },
            new ColumnHeader { Text = "本地路径", Width = 190 },
            new ColumnHeader { Text = "远程路径", Width = 190 },
            new ColumnHeader { Text = "状态", Width = 90 },
            new ColumnHeader { Text = "上次同步", Width = 130 },
        ]);

        // 底部状态栏
        var status = new StatusStrip();
        status.Items.Add(_statusLabel);

        // 实时进度详情面板（Dock Bottom，选中任务即显示；行序：标题→进度条→当前项→最近操作→失败）
        var detailPanel = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1 };
        detailPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detailPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detailPanel.Controls.Add(_detailHeader);
        detailPanel.Controls.Add(_detailBar);
        detailPanel.Controls.Add(_detailCurrent);
        detailPanel.Controls.Add(_detailLog);
        detailPanel.Controls.Add(_detailFailures);

        Controls.Add(_list);
        Controls.Add(detailPanel);
        Controls.Add(toolbar);
        Controls.Add(status);

        _btnAdd.Click += (_, _) => AddTask();
        _btnEdit.Click += (_, _) => EditSelected();
        _btnDelete.Click += (_, _) => DeleteSelected();
        _btnSyncNow.Click += (_, _) => SyncNowSelected();
        _btnPauseResume.Click += (_, _) => PauseResumeSelected();
        _btnLog.Click += (_, _) => ShowLog();
        _autostart.Click += (_, _) =>
        {
            try
            {
                AutostartManager.SetEnabled(_autostart.Checked);
            }
            catch (Exception ex)
            {
                _autostart.Checked = !_autostart.Checked;   // 回滚勾选态
                MessageBox.Show(this, $"设置开机自启失败：{ex.Message}", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        _list.DoubleClick += (_, _) => EditSelected();

        _refreshTimer.Tick += (_, _) => { RefreshRows(); UpdateDetails(); UpdateTaskbar(); };
        _list.ItemChecked += (_, _) => UpdateDetails();
        _refreshTimer.Start();
        RefreshRows();
    }

    private SyncTaskRunner? SelectedRunner()
    {
        // 优先勾选项，其次点击选中项
        if (_list.CheckedItems.Count > 0)
            return _orchestrator?.Find(_list.CheckedItems[0].Text);
        if (_list.SelectedItems.Count > 0)
            return _orchestrator?.Find(_list.SelectedItems[0].Text);
        return null;
    }

    private string? SelectedTaskName()
    {
        if (_list.CheckedItems.Count > 0) return _list.CheckedItems[0].Text;
        if (_list.SelectedItems.Count > 0) return _list.SelectedItems[0].Text;
        return null;
    }

    private void AddTask()
    {
        using var dialog = new TaskEditDialog();
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SaveConfigWith(configs =>
        {
            configs.Add(dialog.Config);
            return true;
        });
        ReloadOrWarn();
        RefreshRows();
        // 新任务自动勾选+选中：列表里立即可见「已选定」，「立即同步」无需再手动勾选
        foreach (ListViewItem item in _list.Items)
        {
            if (item.Text != dialog.Config.Name) continue;
            item.Checked = true;
            item.Selected = true;
            break;
        }
    }

    /// <summary>配置变更后重载编排器。启动失败绝不能静默：任务行会照常显示（来自配置文件），
    /// 用户会误以为任务在跑——必须当场弹窗报真因。</summary>
    private void ReloadOrWarn()
    {
        try
        {
            _orchestrator?.Reload();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"任务已保存，但启动失败：{ex.Message}\n\n请点顶部「查看日志」查看详情。",
                "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void EditSelected()
    {
        var name = SelectedTaskName();
        if (name is null) { Info("请先选中一个任务。"); return; }

        var config = LoadConfigs().FirstOrDefault(c => c.Name == name);
        if (config is null) return;

        using var dialog = new TaskEditDialog(config);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var edited = dialog.Config;
        SaveConfigWith(configs =>
        {
            var idx = configs.FindIndex(c => c.Name == name);
            if (idx < 0) return false;
            configs[idx] = edited;
            return true;
        });
        ReloadOrWarn();
        RefreshRows();
    }

    private void DeleteSelected()
    {
        var name = SelectedTaskName();
        if (name is null) { Info("请先选中一个任务。"); return; }

        if (MessageBox.Show(this, $"确定删除任务「{name}」吗？（同步目录中的文件不受影响）",
                "删除确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        SaveConfigWith(configs =>
        {
            var idx = configs.FindIndex(c => c.Name == name);
            if (idx < 0) return false;
            configs.RemoveAt(idx);
            return true;
        });
        ReloadOrWarn();
        RefreshRows();
    }

    private void SyncNowSelected()
    {
        var runner = SelectedRunner();
        if (runner is not null)
        {
            runner.TriggerNow();
            return;
        }
        var name = SelectedTaskName();
        if (name is null)
        {
            Info(_list.Items.Count == 0
                ? "任务列表为空：请先点「新增」创建同步任务。"
                : "请先在列表中勾选（或点选）一个任务，再立即同步。");
            return;
        }
        // 有任务行但编排器里没有 runner：要么确实禁用，要么启动失败（如部署缺原生库、状态库损坏）——必须区分，不能瞎猜
        var config = LoadConfigs().FirstOrDefault(c => c.Name == name);
        Info(config is not null && !config.Enabled
            ? $"任务「{name}」当前是禁用状态，请点「编辑」勾选「启用任务」后再同步。"
            : $"任务「{name}」已保存但未能启动，请点顶部「查看日志」查看失败原因。");
    }

    private void PauseResumeSelected()
    {
        var runner = SelectedRunner();
        if (runner is not null)
        {
            if (runner.Status.State == SyncTaskState.Paused) runner.Resume(); else runner.Pause();
            return;
        }
        var name = SelectedTaskName();
        if (name is null)
        {
            Info("请先在列表中勾选（或点选）一个任务。");
            return;
        }
        var config = LoadConfigs().FirstOrDefault(c => c.Name == name);
        Info(config is not null && !config.Enabled
            ? $"任务「{name}」当前是禁用状态，无需暂停/恢复。"
            : $"任务「{name}」已保存但未能启动，请点顶部「查看日志」查看失败原因。");
    }

    private void ShowLog()
    {
        new LogForm().Show(this);
    }

    // ---------- 数据 ----------

    private List<SyncTaskConfig> LoadConfigs() => TaskConfigStore.Load(AppPaths.ConfigPath);

    private void SaveConfigWith(Func<List<SyncTaskConfig>, bool> mutate)
    {
        var configs = LoadConfigs();
        if (!mutate(configs)) return;
        TaskConfigStore.Save(AppPaths.ConfigPath, configs);
    }

    private static string ModeName(SyncMode mode) => mode switch
    {
        SyncMode.Bidirectional => "双向同步",
        SyncMode.ToLocal => "本地同步（远→本）",
        SyncMode.ToRemote => "远程同步（本→远）",
        _ => mode.ToString(),
    };

    private static string StateName(SyncTaskState state) => state switch
    {
        SyncTaskState.Idle => "空闲",
        SyncTaskState.Syncing => "同步中",
        SyncTaskState.Paused => "已暂停",
        SyncTaskState.Error => "错误（重试中）",
        _ => state.ToString(),
    };

    /// <summary>任务列表控件（测试访问勾选/选中状态）。</summary>
    internal ListView TaskList => _list;

    private void RefreshRows() => RefreshRows(LoadConfigs());

    internal void RefreshRows(IReadOnlyList<SyncTaskConfig> configs)
    {
        // 整表重建会丢掉用户状态：先记住勾选/选中的任务名，重建后按名恢复。
        // 勾选 = 详情面板跟随该任务，绝不能被每秒一次的定时刷新抹掉。
        var checkedNames = _list.CheckedItems.Cast<ListViewItem>()
            .Select(i => i.Text).ToHashSet(StringComparer.Ordinal);
        var selectedName = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Text : null;

        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var config in configs)
            {
                var runner = _orchestrator?.Find(config.Name);
                var status = runner?.Status;
                var item = new ListViewItem(config.Name);
                item.SubItems.Add(ModeName(config.Mode));
                item.SubItems.Add(config.LocalPath);
                item.SubItems.Add(config.RemotePath);
                item.SubItems.Add(config.Enabled
                    ? StateName(status?.State ?? SyncTaskState.Idle)
                    : "已禁用");
                item.SubItems.Add(status?.LastPassAtUtc is null
                    ? "—"
                    : status.LastPassAtUtc.Value.ToLocalTime().ToString("MM-dd HH:mm:ss"));
                if (status?.State is SyncTaskState.Error)
                    item.ForeColor = Color.Firebrick;
                if (!config.Enabled)
                    item.ForeColor = Color.Gray;
                _list.Items.Add(item);
                if (checkedNames.Contains(config.Name)) item.Checked = true;
                if (config.Name == selectedName) item.Selected = true;
            }
            _statusLabel.Text = $"{configs.Count(c => c.Enabled)}/{configs.Count} 个任务运行中";
            if (_list.SelectedItems.Count > 0)
            {
                var runner = SelectedRunner();
                _btnPauseResume.Text = runner?.Status.State == SyncTaskState.Paused ? "恢复" : "暂停";
            }
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private static void Info(string message)
        => MessageBox.Show(message, "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);

    // ---------- 实时进度详情面板 ----------

    private static string PhaseText(SyncProgressPhase phase) => phase switch
    {
        SyncProgressPhase.Scan => "扫描中",
        SyncProgressPhase.Diff => "比对中",
        SyncProgressPhase.Execute => "同步执行中",
        _ => "空闲",
    };

    private void UpdateDetails()
    {
        var runner = SelectedRunner();
        if (runner is null)
        {
            _detailHeader.Text = "勾选上方任务查看实时进度";
            _detailCurrent.Text = "";
            _detailBar.Visible = false;
            return;
        }

        var status = runner.Status;
        var live = status.Live ?? LiveProgress.Empty;

        if (live.Phase == SyncProgressPhase.Execute && live.Total > 0)
        {
            var rest = Math.Max(0, live.Total - live.Done);
            var speed = BuildSpeedText(live);
            _detailHeader.Text = $"阶段：同步执行中　已完成 {live.Done}/{live.Total}（剩余 {rest}）{speed}{RemainingEtaText(live)}";
            _detailCurrent.Text = live.CurrentItem is null ? "" : $"正在处理：{live.CurrentItem}";
            _detailBar.Visible = true;
            _detailBar.Maximum = live.Total;
            _detailBar.Value = Math.Min(live.Done, live.Total);
        }
        else if (status.State == SyncTaskState.Syncing)
        {
            var head = $"阶段：{PhaseText(live.Phase)}";
            if (live.Phase == SyncProgressPhase.Scan && live.ScannedItems >= 0)
            {
                head += $"　已扫描 {live.ScannedItems:N0} 项";
                var rate = ScanItemsPerSecond(live);
                if (rate is not null) head += $"（{rate.Value:N0} 项/秒）";
                var eta = EstimateScanRemainingSeconds(live);
                if (eta is not null) head += $"，预计剩余{EtaSecondsToText(eta.Value)}";
            }
            head += $"　最近同步：{FormatTime(status.LastPassAtUtc)}";
            _detailHeader.Text = head;
            _detailCurrent.Text = "";
            _detailBar.Visible = false;
        }
        else if (live.Total > 0)
        {
            // 空闲但保留最近一轮的完整进度信息（不折叠成一行摘要）
            var elapsedText = live.PassStartedUtc is not null && live.PassEndedUtc is not null
                ? $"，用时 {(live.PassEndedUtc.Value - live.PassStartedUtc.Value).TotalSeconds:F1} 秒"
                : "";
            _detailHeader.Text = $"上轮同步：完成 {live.Done}/{live.Total}{elapsedText}，共 {FormatBytes(live.BytesDone)}　" +
                                 $"最近同步：{FormatTime(status.LastPassAtUtc)}";
            _detailCurrent.Text = "";
            _detailBar.Visible = true;
            _detailBar.Maximum = Math.Max(1, live.Total);
            _detailBar.Value = Math.Min(live.Done, _detailBar.Maximum);
        }
        else
        {
            var summary = status.LastSummary;
            _detailHeader.Text = summary is null
                ? "空闲　最近同步：尚无"
                : $"空闲　最近同步：{FormatTime(status.LastPassAtUtc)}　（复制 {summary.Copied}，删除 {summary.Deleted}，改名 {summary.Renamed}，冲突 {summary.Conflicts}，失败 {summary.Failed}）";
            _detailCurrent.Text = "";
            _detailBar.Visible = false;
        }

        var logText = string.Join(Environment.NewLine, live.RecentLog);
        if (_detailLog.Text != logText)
        {
            _detailLog.Text = logText;
            _detailLog.SelectionStart = _detailLog.TextLength;
            _detailLog.ScrollToCaret();
        }

        var failLines = live.Failures.Select(f => $"{f.Action.RelPath} — {f.Reason}").ToList();
        if (failLines.Count > 0)
        {
            failLines.Insert(0, "以下动作暂未完成，已自动重试（5秒→15秒→45秒→5分钟封顶）：" + live.NextRetryHint);
        }
        var failText = string.Join(Environment.NewLine, failLines);
        if (_detailFailures.Text != failText)
            _detailFailures.Text = failText;
    }

    private static string FormatTime(DateTime? utc)
        => utc is null ? "尚无" : utc.Value.ToLocalTime().ToString("MM-dd HH:mm:ss");

    /// <summary>把剩余秒数转成人类可读文案（不到 1 秒 / N 秒 / N 分钟）。</summary>
    public static string EtaSecondsToText(double seconds)
    {
        if (seconds < 1) return "不到 1 秒";
        if (seconds < 90) return $"约 {Math.Round(seconds)} 秒";
        return $"约 {Math.Round(seconds / 60)} 分钟";
    }

    /// <summary>扫描速率（项/秒）。启动初期数据不足时返回 null 不显示。</summary>
    private static double? ScanItemsPerSecond(LiveProgress live)
    {
        if (live.Phase != SyncProgressPhase.Scan || live.ScannedItems <= 0 || live.PassStartedUtc is null)
            return null;
        var seconds = (DateTime.UtcNow - live.PassStartedUtc.Value).TotalSeconds;
        if (seconds < 2) return null;
        return live.ScannedItems / seconds;
    }

    /// <summary>扫描剩余时间估算：按上轮扫描规模外推。规模未知/进度过低/接近完成时不给数，避免瞎猜。</summary>
    private static double? EstimateScanRemainingSeconds(LiveProgress live)
    {
        if (live.Phase != SyncProgressPhase.Scan || live.LastScanItems < 100 || live.ScannedItems <= 0
            || live.PassStartedUtc is null)
            return null;
        var fraction = live.ScannedItems / (double)live.LastScanItems;
        if (fraction < 0.15 || fraction >= 0.98) return null;
        var elapsed = (DateTime.UtcNow - live.PassStartedUtc.Value).TotalSeconds;
        if (elapsed <= 0) return null;
        return elapsed / fraction * (1 - fraction);
    }

    /// <summary>执行阶段剩余时间：按文件/秒速度外推。数据不足时不显示。</summary>
    private static string? RemainingEtaText(LiveProgress live)
    {
        if (live.Phase != SyncProgressPhase.Execute || live.Total <= 0 || live.Done <= 0 || live.PassStartedUtc is null)
            return null;
        var seconds = (DateTime.UtcNow - live.PassStartedUtc.Value).TotalSeconds;
        if (seconds < 1) return null;
        var perSecond = live.Done / seconds;
        if (perSecond <= 0) return null;
        var remaining = (live.Total - live.Done) / perSecond;
        if (remaining < 0.5) return null;
        return $"，预计剩余{EtaSecondsToText(remaining)}";
    }

    private static string BuildSpeedText(LiveProgress live)
    {
        if (live.PassStartedUtc is null) return "";
        var seconds = (DateTime.UtcNow - live.PassStartedUtc.Value).TotalSeconds;
        if (seconds < 0.5) return "";
        var filesPerSec = live.Done / seconds;
        var mbPerSec = live.BytesDone / seconds / (1024 * 1024);
        return $"　速度：{filesPerSec:F1} 文件/秒（{mbPerSec:F2} MB/s）";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 * 1024 => $"{bytes / 1024.0 / 1024 / 1024:F2} GB",
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024:F2} MB",
        >= 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B",
    };

    // ---------- 任务栏进度 ----------

    private void UpdateTaskbar()
    {
        if (!IsHandleCreated) return;
        var tasks = _orchestrator?.Tasks ?? [];
        var (done, total) = tasks
            .Where(t => t.Status.State == SyncTaskState.Syncing && t.Status.Live is { Total: > 0 })
            .Aggregate((0, 0), (acc, t) => (acc.Item1 + t.Status.Live!.Done, acc.Item2 + t.Status.Live!.Total));

        if (total > 0)
        {
            TaskbarProgress.SetState(Handle, TaskbarProgressState.Normal);
            TaskbarProgress.SetValue(Handle, done, total);
        }
        else if (tasks.Any(t => t.Status.State == SyncTaskState.Syncing))
        {
            TaskbarProgress.SetState(Handle, TaskbarProgressState.Indeterminate);
        }
        else if (tasks.Any(t => t.Status.State == SyncTaskState.Error))
        {
            TaskbarProgress.SetState(Handle, TaskbarProgressState.Error);
        }
        else if (tasks.Any(t => t.Status.State == SyncTaskState.Paused))
        {
            TaskbarProgress.SetState(Handle, TaskbarProgressState.Paused);
        }
        else
        {
            TaskbarProgress.SetState(Handle, TaskbarProgressState.NoProgress);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 托盘常驻：点关闭 = 隐藏窗口
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }
}
