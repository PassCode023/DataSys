using DataSys.App.Resources;
using DataSys.Core.Config;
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

    public MainForm(SyncOrchestrator? orchestrator = null)
    {
        _orchestrator = orchestrator;

        Text = "DataSys 文件同步";
        MinimumSize = new Size(760, 420);
        Size = new Size(960, 560);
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

        // 任务列表
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.HideSelection = true;
        _list.MultiSelect = false;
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

        Controls.Add(_list);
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

        _refreshTimer.Tick += (_, _) => RefreshRows();
        _refreshTimer.Start();
        RefreshRows();
    }

    private SyncTaskRunner? SelectedRunner()
    {
        if (_list.SelectedItems.Count == 0) return null;
        var name = _list.SelectedItems[0].Text;
        return _orchestrator?.Find(name);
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
        _orchestrator?.Reload();
        RefreshRows();
    }

    private void EditSelected()
    {
        var name = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Text : null;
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
        _orchestrator?.Reload();
        RefreshRows();
    }

    private void DeleteSelected()
    {
        var name = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Text : null;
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
        _orchestrator?.Reload();
        RefreshRows();
    }

    private void SyncNowSelected()
    {
        var runner = SelectedRunner();
        if (runner is null) { Info("请先选中一个任务。"); return; }
        runner.TriggerNow();
    }

    private void PauseResumeSelected()
    {
        var runner = SelectedRunner();
        if (runner is null) { Info("请先选中一个任务。"); return; }
        if (runner.Status.State == SyncTaskState.Paused) runner.Resume(); else runner.Pause();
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

    private void RefreshRows()
    {
        var configs = LoadConfigs();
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
