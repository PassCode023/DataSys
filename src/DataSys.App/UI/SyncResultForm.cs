using DataSys.Core.Exec;
using DataSys.Core.Runtime;

namespace DataSys.App.UI;

/// <summary>
/// 同步结果明细窗口：上半部任务结果一览（状态/复制/删除/改名/冲突/失败计数），
/// 下半部失败明细（哪个文件、为什么失败、失败后的处理方式），每秒自动刷新。
/// </summary>
public sealed class SyncResultForm : Form
{
    private readonly SyncOrchestrator? _orchestrator;
    private readonly DataGridView _taskGrid = new();
    private readonly DataGridView _fileGrid = new();
    private readonly DataGridView _failGrid = new();
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 1000 };
    private string _taskSig = "";
    private string _failSig = "";
    private string _fileSig = "";
    private Button _btnResetTotals = null!;

    /// <summary>累计口径说明（v2.0.0 S5-b，测试锁定文案）。</summary>
    internal const string TotalsCaption = "累计 = 本次运行以来的合计，重启后清零";
    internal Button ResetTotalsButton => _btnResetTotals;

    private void ResetTotalsConfirmed()
    {
        var confirm = MessageBox.Show(this, "把全部任务的累计计数清零？", "清零确认",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;
        foreach (var runner in _orchestrator?.Tasks ?? [])
            runner.ResetTotals();
        RefreshAll();
    }

    public SyncResultForm(SyncOrchestrator? orchestrator = null)
    {
        _orchestrator = orchestrator;

        Text = "同步结果明细";
        MinimumSize = new Size(860, 560);
        Size = new Size(960, 640);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）

        InitGrid(_taskGrid, new[]
        {
            ("task", "任务", 110), ("state", "状态", 90), ("last", "最近同步", 130),
            ("copied", "累计复制", 60), ("deleted", "累计删除", 60), ("renamed", "累计改名", 60),
            ("conflicts", "累计冲突", 60), ("failed", "累计失败", 60),
        });
        InitGrid(_fileGrid, new[]
        {
            ("time", "时间", 120), ("file", "文件", 260), ("action", "动作", 110),
            ("size", "大小", 70), ("result", "结果", 60),
        });
        InitGrid(_failGrid, new[]
        {
            ("task", "任务", 100), ("file", "失败文件/目录", 200), ("reason", "失败原因", 260), ("handling", "处理方式", 200),
        });

        // 累计口径说明 + 清零（v2.0.0 S5-b）：累计是进程内合计，此前既无口径说明也无清零入口
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(8, 6, 8, 2) };
        var caption = new Label
        {
            Text = TotalsCaption,
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Margin = new Padding(3, 6, 12, 3),
            Anchor = AnchorStyles.Left,
        };
        _btnResetTotals = new Button { Text = "清零", AutoSize = true };
        _btnResetTotals.Click += (_, _) => ResetTotalsConfirmed();
        top.Controls.Add(caption);
        top.Controls.Add(_btnResetTotals);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        layout.Controls.Add(_taskGrid, 0, 0);
        layout.Controls.Add(_fileGrid, 0, 1);
        layout.Controls.Add(_failGrid, 0, 2);
        Controls.Add(layout);
        Controls.Add(top);   // Dock 顺序：后加的先填充——top 贴顶，layout 占其余全部
        UiTheme.Apply(this);

        // 路径这类没有空格的长串不会在单元格中间折行、会被列边缘切掉：显示时按列宽插入折行点（见 GridText）
        foreach (var grid in new[] { _fileGrid, _failGrid })
            grid.CellFormatting += OnGridCellFormatting;

        _refreshTimer.Tick += (_, _) => RefreshAll();
        RefreshAll();
    }

    private void OnGridCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (sender is not DataGridView grid || e.Value is not string text || e.DesiredType != typeof(string))
            return;
        e.Value = GridText.BreakLongRuns(text, grid.Columns[e.ColumnIndex].Width, grid.Font);
    }

    /// <summary>隐藏（托盘/关闭按钮）期间停表：不可见的窗口每秒重绑三张网格纯属浪费；
    /// 再次显示时恢复。窗口真正关闭（Dispose）时随窗体销毁。</summary>
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) _refreshTimer.Start();
        else _refreshTimer.Stop();
    }

    /// <summary>刷新计时器运行状态（测试断言隐藏停表）。</summary>
    internal bool RefreshTimerEnabled => _refreshTimer.Enabled;

    private static void InitGrid(DataGridView grid, (string name, string title, int weight)[] columns)
    {
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.RowHeadersVisible = false;
        grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.BorderStyle = BorderStyle.None;
        // 单元格自动换行、行高随内容：长路径/处理说明折行显示，而不是被省略号截掉（v1.7.2）。
        // 行高自适应只对屏幕上看得见的行做（AllCells 模式下每加一行都重算全部已有行，行数一多界面就卡死）
        grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCells;
        foreach (var (name, title, weight) in columns)
        {
            grid.Columns.Add(name, title);
            grid.Columns[^1].FillWeight = weight;
        }
    }

    private void RefreshAll()
    {
        try
        {
            var tasks = _orchestrator?.Tasks ?? [];
            var taskRows = new List<string[]>();
            var fileRows = new List<string[]>();
            var failRows = new List<string[]>();
            foreach (var runner in tasks)
            {
                var status = runner.Status;
                var s = status.LastSummary;
                var totals = status.Live?.Totals;
                taskRows.Add(
                [
                    runner.Name,
                    StateText(status.State),
                    status.LastPassAtUtc is null ? "—" : status.LastPassAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    (totals?.Copied ?? 0).ToString(),
                    (totals?.Deleted ?? 0).ToString(),
                    (totals?.Renamed ?? 0).ToString(),
                    (totals?.Conflicts ?? 0).ToString(),
                    (totals?.Failed ?? 0).ToString(),
                ]);
                var hint = status.Live?.NextRetryHint;
                // 读不出来的目录（v1.7.5）：整段子树本轮没同步，与失败动作一样要重试，一样进这张表
                foreach (var e in status.Live?.ScanErrors ?? [])
                {
                    failRows.Add(
                        [
                            runner.Name,
                            $"{(e.OnLocalSide ? "本地" : "远程")}：{e.RelPath}",
                            e.Reason,
                            "目录读不出来，已跳过（其下文件本轮未同步，其余照常）" + hint,
                        ]);
                }
                foreach (var f in status.Live?.Failures ?? [])
                {
                    failRows.Add(
                    [
                        runner.Name,
                        f.Action.RelPath,
                        f.Reason,
                        string.IsNullOrEmpty(hint) ? "已加入自动重试队列" : hint,
                    ]);
                }
                foreach (var a in status.Live?.LastActions ?? [])
                {
                    // 结果列写明实际效果，而不是含糊的"成功"：同步了=已同步；冲突=已解决两端一致；没成功=失败
                    var resultText = !a.Success ? "失败"
                        : a.Kind == "冲突" ? "已解决，两端一致"
                        : a.Kind == "删除" ? "已删除"
                        : "已同步";
                    fileRows.Add(
                    [
                        a.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                        a.RelPath,
                        string.IsNullOrEmpty(a.Summary) ? a.Kind : a.Summary,
                        a.Bytes > 0 ? a.Bytes.ToString("N0") + " B" : "—",
                        resultText,
                    ]);
                }
            }

            BindRows(_taskGrid, taskRows, ref _taskSig);
            BindRows(_failGrid, failRows, ref _failSig);
            BindRows(_fileGrid, fileRows, ref _fileSig);
        }
        catch
        {
            // 刷新失败不影响主流程，下个周期重试
        }
    }

    private static void BindRows(DataGridView grid, List<string[]> rows, ref string signature)
    {
        var sig = string.Join("§", rows.Select(r => string.Join("|", r)));
        if (sig == signature) return;
        signature = sig;
        grid.Rows.Clear();
        foreach (var r in rows) grid.Rows.Add(r);
    }

    private static string StateText(SyncTaskState state) => state switch
    {
        SyncTaskState.Idle => "等待文件变化",
        SyncTaskState.Syncing => "同步中",
        SyncTaskState.Paused => "已暂停",
        SyncTaskState.Error => "错误（重试中）",
        _ => state.ToString(),
    };

    /// <summary>网格访问器（测试断言行数据）。</summary>
    internal DataGridView TaskGrid => _taskGrid;

    internal DataGridView FileGrid => _fileGrid;

    internal DataGridView FailGrid => _failGrid;

    /// <summary>整窗截图留档（交付前自检；离屏窗体同样有效）。</summary>
    internal void CaptureScreenshot(string path)
    {
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();   // 明细窗口可反复打开，保留刷新状态
            return;
        }
        _refreshTimer.Stop();
        base.OnFormClosing(e);
    }
}
