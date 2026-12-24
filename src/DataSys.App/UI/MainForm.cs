using DataSys.App.Resources;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.App.UI;

/// <summary>任务管理主窗体：任务列表 + 操作按钮 + 状态栏。全部 Dock 布局，杜绝控件重叠。</summary>
public sealed class MainForm : Form
{
    private readonly SyncOrchestrator? _orchestrator;
    private readonly ISyncLogger? _log;   // v2.1 B4：错误弹窗走 UiError（编号写入同一引擎日志）
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 1000 };

    private readonly ListView _list = new();

    // 悬浮显示（v1.7.3）：任务列表列宽固定，长任务名 / 长路径会被省略号截断；详情头部与「正在处理」是
    // 固定高度的单行标签，放不下时截断。鼠标停在被截断的文字上显示完整内容。
    private readonly ToolTip _listTip = new() { ShowAlways = true };
    private readonly ToolTip _detailTip = new() { ShowAlways = true };
    private string? _listTipText;
    // v2.2.0 小白导向精简：工具条只留常用六项（管任务三项 + 对当前任务三项），按钮名说「做什么」；
    // 同步记录 / 运行日志 / 内容校验 / 开机自动启动收进「更多 ▾」（出事了才看、手动才用、设一次就不碰）
    private readonly Button _btnAdd = new() { Text = "新建同步", AutoSize = true };
    private readonly Button _btnEdit = new() { Text = "修改设置", AutoSize = true };
    private readonly Button _btnDelete = new() { Text = "删除", AutoSize = true };
    private readonly Button _btnSyncNow = new() { Text = "立即同步", AutoSize = true };
    private readonly Button _btnPauseResume = new() { Text = "暂停", AutoSize = true };
    private readonly Button _btnHistory = new() { Text = "找回旧文件", AutoSize = true };
    private readonly Button _btnMore = new() { Text = "更多 ▾", AutoSize = true };
    private readonly ToolStripMenuItem _miResults = new("同步记录");
    private readonly ToolStripMenuItem _miLog = new("运行日志");
    private readonly ToolStripMenuItem _miVerify = new("内容校验…");   // 「…」= 点了还会先确认
    private readonly ToolStripMenuItem _miAutostart = new("开机时自动启动")
    {
        CheckOnClick = true,
        Checked = AutostartManager.IsEnabled(),
    };
    private readonly ToolStripStatusLabel _statusLabel = new("就绪");
    // 顶部工具条。WrapContents 保留作保险：六项加「更多 ▾」在最小 720 宽下一行放得下
    //（NoviceUiV22Tests 锁定），万一放不下也只是换行，绝不出裁切
    private readonly FlowLayoutPanel _toolbar = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        WrapContents = true,
        Padding = new Padding(8),
    };
    internal FlowLayoutPanel Toolbar => _toolbar;
    internal Button MoreButton => _btnMore;
    private readonly ContextMenuStrip _moreMenu = new() { Font = UiTheme.UiFont };
    internal ContextMenuStrip MoreMenu => _moreMenu;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<string, string, bool>? ConfirmPrompt { get; set; }
    private readonly Label _detailHeader = new()
    {
        Text = "点选上方任务查看实时进度",
        AutoSize = false,
        Height = 26,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 4, 0, 0),
        AutoEllipsis = true,   // 单行固定高度：任务名很长时显示省略号（而不是直接切掉），全文靠悬浮提示
    };
    private readonly FlatProgressBar _detailBar = new()
    {
        Dock = DockStyle.Top,
        Height = 8,
        Margin = new Padding(10, 4, 10, 4),
        Visible = false,
    };
    private readonly Label _detailInfo = new()
    {
        Text = "",
        AutoSize = false,
        Height = 24,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 2, 0, 0),
        AutoEllipsis = true,
    };
    private readonly Label _detailCurrent = new()
    {
        Text = "",
        AutoSize = false,
        Height = 24,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 2, 0, 0),
        ForeColor = UiTheme.TextSecondary,
        AutoEllipsis = true,   // 「正在处理：<路径>」路径很长时同理
    };
    private readonly TextBox _detailLog = new()
    {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Vertical,
        Font = UiTheme.MonoFont,
        Height = 90,
    };
    // v2.1 B4：失败卡片（摘要行 + 按钮行 + 三列网格：位置/原因/建议），替换旧红字长句文本框
    private readonly Label _failureSummary = new()
    {
        Text = "",
        AutoSize = false,
        Height = 24,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 2, 0, 0),
        ForeColor = UiTheme.Error,
        AutoEllipsis = true,
        Visible = false,
    };
    private readonly DataGridView _failureGrid = new()
    {
        Dock = DockStyle.Fill,
        Height = 104,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BorderStyle = BorderStyle.None,
        Visible = false,
    };
    private string _failureSig = "";
    // 情景按钮行（v2.2.0：只在相关情况下出现，平时整行收起不占高度）：「立即重试」——详情面板跟随的任务
    // 本轮有读不出来的目录/失败动作时出现（v1.7.5，原名「重新扫描同步」），点一下立即重跑一轮完整同步
    //（不等自动重试）；「重试还原」——上次还原有文件失败时同一个按钮变过去；「取消校验」——内容校验
    // 排队/进行中出现，紧挨着它要中止的那条校验进度（入口在「更多 ▾」，取消放这里才找得到）。
    // 不与详情头部同行：头部是单行定高标签，再让出按钮宽度文字只会更早省略
    private readonly Button _btnRescan = new() { Text = "立即重试", AutoSize = true, Margin = new Padding(0, 3, 3, 3) };
    private readonly Button _btnCancelVerify = new() { Text = "取消校验", AutoSize = true, Margin = new Padding(0, 3, 3, 3), Visible = false };
    internal bool CancelVerifyButtonVisible => _btnCancelVerify.Visible;
    private readonly FlowLayoutPanel _rescanRow = new()
    {
        Dock = DockStyle.Top,
        AutoSize = true,
        WrapContents = false,
        Padding = new Padding(10, 0, 0, 0),   // 与详情头部文字左对齐（头部 Padding.Left = 10）
        Margin = new Padding(3, 0, 3, 0),
        Visible = false,
    };
    private readonly DataGridView _conflictGrid = new()
    {
        Dock = DockStyle.Fill,
        Height = 112,   // 表头 + 两行折行内容（单元格自动换行后每行约两倍高，v1.7.2）
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BorderStyle = BorderStyle.None,
        Visible = false,
    };
    private IReadOnlyList<ConflictResult>? _boundConflicts;
    private readonly SpeedTracker _speed = new();   // v2.0.0 S5-c：速度三数字统一滑动窗口口径
    private readonly HashSet<string> _checkedNames;   // 勾选的任务（跨启动记忆，详情面板跟随）
    private bool _firstRestore = true;
    private List<SyncTaskConfig> _configs = [];   // 配置缓存：只在保存/重载时读盘，每秒刷新不碰 tasks.json

    public MainForm(SyncOrchestrator? orchestrator = null, ISyncLogger? log = null)
    {
        _orchestrator = orchestrator;
        _log = log;
        _checkedNames = LoadCheckedNames();

        Text = $"DataSys 文件同步 v{AppInfo.DisplayVersion}";
        // v1.7.4：默认与最小尺寸收窄到 1080p@150%（逻辑工作区 1280×688）内——
        // 旧默认 960×840 / 最小 760×700 在 1366×768@100% 与 1080p@150% 下都放不下
        MinimumSize = new Size(720, 620);
        Size = new Size(960, 680);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准：高 DPI 按比例缩放，详情面板固定行高不再截字（v1.6.0）
        Icon = TrayIcons.WindowIcon();   // 与 exe 图标同源（绿双向箭头）

        // 冲突表列：文件 | 情况 | 保留版本 | 被替换的旧版 | 当前状态
        _conflictGrid.Columns.Add("file", "文件");
        _conflictGrid.Columns.Add("reason", "原因");
        _conflictGrid.Columns.Add("winner", "保留版本");
        _conflictGrid.Columns.Add("copy", "被替换的旧版");
        _conflictGrid.Columns.Add("result", "结果");
        _conflictGrid.Columns["file"]!.FillWeight = 24;
        _conflictGrid.Columns["reason"]!.FillWeight = 14;
        _conflictGrid.Columns["winner"]!.FillWeight = 18;
        _conflictGrid.Columns["copy"]!.FillWeight = 32;
        _conflictGrid.Columns["result"]!.FillWeight = 12;
        // 单元格自动换行、行高随内容：长文件名/副本名折行显示，而不是被省略号截掉（v1.7.2）
        _conflictGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        // 行高自适应只对屏幕上看得见的行做：AllCells 模式下每加一行都要把已有行全部重算一遍，
        // 实测 1 万行绑定要 9.4 秒、界面全程卡死（DisplayedCells：1 万行不到 1 秒）
        _conflictGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCells;

        // 失败卡片三列：位置 / 原因 / 建议（列宽/折行/行高口径同冲突表）
        _failureGrid.Columns.Add("loc", "位置");
        _failureGrid.Columns.Add("reason", "原因");
        _failureGrid.Columns.Add("advice", "建议");
        _failureGrid.Columns["loc"]!.FillWeight = 26;
        _failureGrid.Columns["reason"]!.FillWeight = 37;
        _failureGrid.Columns["advice"]!.FillWeight = 37;
        _failureGrid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        _failureGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCells;
        _failureGrid.CellFormatting += (_, e) =>
        {
            if (e.Value is string text && e.DesiredType == typeof(string))
                e.Value = GridText.BreakLongRuns(text, _failureGrid.Columns[e.ColumnIndex].Width, _failureGrid.Font);
        };

        // 顶部工具条（v2.2.0）：管任务三项 | 对当前任务三项 | 更多 ▾。细竖线只是分组，不承载内容
        _toolbar.Controls.AddRange([
            _btnAdd, _btnEdit, _btnDelete,
            ToolbarSeparator(),
            _btnSyncNow, _btnPauseResume, _btnHistory,
            ToolbarSeparator(),
            _btnMore,
        ]);
        _moreMenu.Items.AddRange([
            _miResults, _miLog,
            new ToolStripSeparator(),
            _miVerify,
            new ToolStripSeparator(),
            _miAutostart,
        ]);

        // 任务列表（点选 = 当前任务：按钮与详情面板都以它为准；勾选 = 启动时的默认查看项，v2.2.0）
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.HideSelection = true;
        _list.MultiSelect = false;
        _list.CheckBoxes = true;
        _list.MouseMove += (_, e) => ShowListTooltip(e.Location);
        _list.SmallImageList = CreateStateImageList();
        _list.Columns.AddRange([
            new ColumnHeader { Text = "任务名" },
            new ColumnHeader { Text = "模式" },
            new ColumnHeader { Text = "本地路径" },
            new ColumnHeader { Text = "远程路径" },
            new ColumnHeader { Text = "状态" },
            new ColumnHeader { Text = "上次同步" },
            new ColumnHeader { Text = "进度" },
        ]);
        // v1.8.1：列宽按窗口可用宽动态分配（ComputeColumnWidths），窗口缩放跟随；
        // 固定列宽合计超窗口可用宽曾把「上次同步/状态」切出可视区
        ApplyColumnWidths();
        _list.ClientSizeChanged += (_, _) => ApplyColumnWidths();

        // 底部状态栏
        var status = new StatusStrip();
        status.Items.Add(_statusLabel);

        // 实时进度详情面板（Dock Bottom，选中任务即显示；v2.1 行序：
        // 标题→进度条→进度信息→当前项→冲突表→最近操作→失败摘要→按钮行→失败网格）
        var detailPanel = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1 };
        detailPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 9; i++) detailPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _rescanRow.Controls.AddRange([_btnRescan, _btnCancelVerify]);
        detailPanel.Controls.Add(_detailHeader, 0, 0);
        detailPanel.Controls.Add(_detailBar, 0, 1);
        detailPanel.Controls.Add(_detailInfo, 0, 2);
        detailPanel.Controls.Add(_detailCurrent, 0, 3);
        detailPanel.Controls.Add(_conflictGrid, 0, 4);
        detailPanel.Controls.Add(_detailLog, 0, 5);
        detailPanel.Controls.Add(_failureSummary, 0, 6);
        detailPanel.Controls.Add(_rescanRow, 0, 7);
        detailPanel.Controls.Add(_failureGrid, 0, 8);

        Controls.Add(_list);
        Controls.Add(detailPanel);
        Controls.Add(_toolbar);
        Controls.Add(status);

        // v2.1 B2：扁平主题在控件装配完成后显式应用（门禁/测试直接 new 窗体也会走到这里），
        // 应用后按新字体重新度量列表列宽
        UiTheme.Apply(this);
        ApplyColumnWidths();

        _btnAdd.Click += (_, _) => AddTask();
        _btnEdit.Click += (_, _) => EditSelected();
        _btnDelete.Click += (_, _) => DeleteSelected();
        _btnSyncNow.Click += (_, _) => SyncNowSelected();
        _btnPauseResume.Click += (_, _) => PauseResumeSelected();
        _btnHistory.Click += (_, _) => ShowHistory();
        _btnMore.Click += (_, _) => _moreMenu.Show(_btnMore, new Point(0, _btnMore.Height));
        _miResults.Click += (_, _) => ShowResults();
        _miLog.Click += (_, _) => ShowLog();
        _miVerify.Click += (_, _) => VerifyContentSelected();
        _miAutostart.Click += (_, _) =>
        {
            try
            {
                AutostartManager.SetEnabled(_miAutostart.Checked);
            }
            catch (Exception ex)
            {
                _miAutostart.Checked = !_miAutostart.Checked;   // 回滚勾选态
                UiError.Show(this, _log, "设置开机自动启动失败", ex);
            }
        };
        _btnRescan.Click += (_, _) => ClickRescan();
        _btnCancelVerify.Click += (_, _) => ClickCancelVerify();
        _list.DoubleClick += (_, _) => EditSelected();

        _refreshTimer.Tick += (_, _) => { RefreshRows(); UpdateDetails(); UpdateTaskbar(); };
        _list.ItemChecked += (_, e) =>
        {
            // v2.2.0：勾选一行即选中它——点选与勾选指向同一个任务（勾选只多一层含义：启动时的默认查看项）。
            // 旧规则里勾选只驱动详情面板、按钮却作用于点选行，两者可以不是同一个任务
            if (e.Item is { Checked: true } checkedItem && !checkedItem.Selected) checkedItem.Selected = true;
            UpdateDetails();
            SaveCheckedNames();
        };
        _configs = LoadConfigs();
        RefreshRows();
    }

    /// <summary>工具条分组之间的细竖线。用 Panel 不用 Label：主题层会把 Label 背景设成透明，线就没了。</summary>
    private static Panel ToolbarSeparator()
        => new()
        {
            AutoSize = false,
            Size = new Size(1, 16),
            Margin = new Padding(6, 7, 6, 3),   // 左右各留 6px；上边距让 16px 的线落在约 25px 高的按钮行中间
            BackColor = UiTheme.ButtonBorder,
        };

    /// <summary>托盘隐藏期间停表：窗口不可见就没人看进度，每秒读配置+刷新列表纯属浪费
    /// （旧实现隐藏后照跑，且每秒重写 ui-state.json）。显示时恢复并立即刷新一轮。</summary>
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            RefreshRows();
            _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    /// <summary>刷新计时器运行状态（测试断言托盘隐藏停表）。</summary>
    internal bool RefreshTimerEnabled => _refreshTimer.Enabled;

    /// <summary>当前任务（新建/修改/删除/立即同步/暂停/找回旧文件/内容校验，以及详情面板）：
    /// 优先点选行（高亮），无点选时回退到勾选项。
    /// v1.5.0 修正：旧实现勾选优先于点选——勾了任务A后点选高亮任务B再点「删除」，删的是A（误删陷阱）。</summary>
    internal string? SelectedTaskName()
    {
        if (_list.SelectedItems.Count > 0) return _list.SelectedItems[0].Text;
        if (_list.CheckedItems.Count > 0) return _list.CheckedItems[0].Text;
        return null;
    }

    private SyncTaskRunner? SelectedRunner()
        => SelectedTaskName() is { } name ? _orchestrator?.Find(name) : null;

    /// <summary>详情面板跟随的目标（v2.2.0 统一）：与按钮目标同源——点哪一行，按钮和详情都是这一行；
    /// 没有点选时（如刚启动）回退到勾选项（勾选 = 启动时的默认查看项）。
    /// 旧规则面板跟随勾选的行、按钮却作用于点选的行：勾着 A 点一下 B，面板显示 A、「立即同步」却作用在 B 上。</summary>
    private SyncTaskRunner? TrackedRunner() => SelectedRunner();

    private async void AddTask()
    {
        using var dialog = new TaskEditDialog(null, _configs.Select(c => c.Name));
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (!SaveConfigWith(configs =>
        {
            configs.Add(dialog.Config);
            return true;
        })) return;   // 写盘失败已在弹窗说明，任务未变更，不重载
        await ReloadOrWarnAsync();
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

    private static Task _reloadChain = Task.CompletedTask;   // 连续保存的重载按链串行：后一次覆盖前一次的最终状态
    private int _reloadUiBusy;

    /// <summary>配置变更后重载编排器。v1.7.4 起在后台线程执行：重载要先取消进行中的通道再 Join（最长 10 秒），
    /// 在 UI 线程上同步等会卡死主窗体（大文件通道取消前甚至要等整个文件传完）。启动失败绝不能静默：
    /// 任务行会照常显示（来自配置文件），用户会误以为任务在跑——必须当场弹窗报真因。</summary>
    private async Task ReloadOrWarnAsync(string? renameFrom = null, string? renameTo = null)
    {
        if (_orchestrator is null) return;
        var orchestrator = _orchestrator;
        var prev = _reloadChain;
        var reload = Task.Run(async () =>
        {
            try { await prev.ConfigureAwait(false); } catch { /* 前一次的报错已在它自己的 await 处弹窗 */ }
            // 改名迁移必须在 Reload 之前（旧 runner 的连接池会锁库文件；后台链上做，不卡 UI 线程）
            if (renameFrom is not null && renameTo is not null)
                orchestrator.RenameTaskState(renameFrom, renameTo);
            orchestrator.Reload();
        });
        _reloadChain = reload;
        if (Interlocked.Increment(ref _reloadUiBusy) == 1)
            UseWaitCursor = true;
        try
        {
            await reload;
        }
        catch (Exception ex)
        {
            UiError.Show(this, _log, "任务已保存，但启动失败", ex);
        }
        finally
        {
            if (Interlocked.Decrement(ref _reloadUiBusy) == 0)
                UseWaitCursor = false;
        }
    }

    private async void EditSelected()
    {
        var name = SelectedTaskName();
        if (name is null) { Info("请先选中一个任务。"); return; }

        var config = _configs.FirstOrDefault(c => c.Name == name);
        if (config is null) return;

        using var dialog = new TaskEditDialog(config, _configs.Where(c => c.Name != config.Name).Select(c => c.Name));
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var edited = dialog.Config;
        if (!SaveConfigWith(configs =>
        {
            var idx = configs.FindIndex(c => c.Name == name);
            if (idx < 0) return false;
            configs[idx] = edited;
            return true;
        })) return;   // 写盘失败已在弹窗说明，任务未变更，不重载
        // v1.9：改名时把状态库与历史目录一并迁到新稳定名（基线续用，不重新全量重扫重哈希）
        var renamed = edited.Name != name;
        await ReloadOrWarnAsync(renamed ? name : null, renamed ? edited.Name : null);
        RefreshRows();
    }

    private async void DeleteSelected()
    {
        var name = SelectedTaskName();
        if (name is null) { Info("请先在列表中点选一个任务。"); return; }

        if (!Confirm($"删除任务「{name}」？\n\n只是不再同步这一对文件夹，两边文件夹里的文件都不会动。",
                "删除任务")) return;

        if (!SaveConfigWith(configs =>
        {
            var idx = configs.FindIndex(c => c.Name == name);
            if (idx < 0) return false;
            configs.RemoveAt(idx);
            return true;
        })) return;   // 写盘失败已在弹窗说明，任务未变更，不重载
        await ReloadOrWarnAsync();
        RefreshRows();
    }

    /// <summary>是/否确认框，默认焦点在「否」（v2.2.0）：删除、内容校验这类不该一回车就发生的操作，
    /// 闭眼按回车不会误触发。<see cref="ConfirmPrompt"/> 供测试替换（参数：内容、标题；返回 true = 是）。</summary>
    private bool Confirm(string message, string caption)
        => ConfirmPrompt?.Invoke(message, caption)
           ?? MessageBox.Show(this, message, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
               MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    /// <summary>任务行在、但没有在跑的原因提示（立即同步 / 暂停恢复共用，同一口径）：禁用 / 配置错误 / 启动失败。</summary>
    private string NotRunningHint(string name)
    {
        var config = _configs.FirstOrDefault(c => c.Name == name);
        if (config is not null && !config.Enabled)
            return $"任务「{name}」现在是禁用状态。想让它同步，请点「修改设置」，勾上「启用任务」再保存。";
        var taskError = TaskErrorForName(name, config);
        return taskError is not null
            ? $"任务「{name}」启动不了：{TaskErrorHeadline(taskError)}\n请点「修改设置」改好后保存。"
            : $"任务「{name}」保存了但没有启动起来。\n请点工具条右侧的「更多 ▾」→「运行日志」查看原因。";
    }

    /// <summary>暂停/恢复按钮文案（v1.8.1，纯函数）：与实际动作取同一个任务——旧实现文案只在
    /// 有点选行时刷新，而动作会回退到勾选项，仅勾选一个已暂停任务时按钮显示「暂停」、
    /// 点击实际执行「恢复」，文案与动作相反。</summary>
    internal static string PauseResumeButtonText(SyncTaskState state)
        => state == SyncTaskState.Paused ? "恢复" : "暂停";

    private void SyncNowSelected()
    {
        if (SelectedRunner() is { } runner)
        {
            SyncNow(runner);
            return;
        }
        var name = SelectedTaskName();
        if (name is null)
        {
            Info(_list.Items.Count == 0
                ? "还没有任务。点「新建同步」，选好要同步的两个文件夹，就会自动开始同步。"
                : "请先在列表中点选一个任务，再点「立即同步」。");
            return;
        }
        Info(NotRunningHint(name));
    }

    /// <summary>任务无法启动的原因（v2.0.3）：编排器记录校验/启动失败原因；无编排器时现场按同一校验规则兜底。</summary>
    private string? TaskErrorForName(string name, SyncTaskConfig? config = null)
    {
        config ??= _configs.FirstOrDefault(c => c.Name == name);
        return _orchestrator?.GetTaskError(name)
               ?? (config is not null && config.Enabled ? TaskConfigValidator.Validate(config) : null);
    }

    internal static string TaskErrorStatusText(string taskError)
        => taskError.StartsWith("启动失败：", StringComparison.Ordinal) ? "启动失败" : "配置错误";

    internal static string TaskErrorHeadline(string taskError)
    {
        if (taskError.StartsWith("配置无效：", StringComparison.Ordinal))
            return "配置错误：" + taskError["配置无效：".Length..];
        if (taskError.StartsWith("启动失败：", StringComparison.Ordinal))
            return taskError;
        return "配置错误：" + taskError;
    }

    /// <summary>对一个任务立即触发一轮同步：「立即同步」与详情面板的「立即重试」共用（暂停中给出提示，同一口径）。</summary>
    private void SyncNow(SyncTaskRunner runner)
    {
        if (runner.Status.State == SyncTaskState.Paused)
        {
            Info(PausedSyncHint(runner.Name));
            return;
        }
        runner.TriggerNow();
    }

    /// <summary>详情面板的「立即重试」/「重试还原」（v2.0.3，原名「重新扫描同步」）：最近一次还原有失败文件时
    /// 同一个按钮变成重试还原（不必回找回旧文件窗口重选时间点）；否则立即重跑一轮完整同步——重新扫描、
    /// 重新比对、补上读不出来的目录里落下的文件（跳过防抖，不等自动重试）。</summary>
    internal void ClickRescan()
    {
        if (TrackedRunner() is { } runner)
        {
            if (runner.HasFailedRestoreToRetry)
            {
                if (!runner.TryRetryLastRestore())
                    Info("任务已暂停或已停止，请先恢复后再重试还原。");
                return;
            }
            SyncNow(runner);
        }
    }

    internal static string RescanButtonText(bool retryRestore)
        => retryRestore ? "重试还原" : "立即重试";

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
            Info("请先在列表中点选一个任务。");
            return;
        }
        var config = _configs.FirstOrDefault(c => c.Name == name);
        if (config is not null && !config.Enabled)
        {
            Info($"任务「{name}」现在是禁用状态，不需要暂停。");
            return;
        }
        Info(NotRunningHint(name));
    }

    private LogForm? _logForm;
    private SyncResultForm? _resultForm;

    /// <summary>测试访问：复用后的单例窗口（断言重复打开不再累积实例）。</summary>
    internal LogForm? OpenedLogForm => _logForm;

    /// <summary>查看日志窗口入口（internal 供测试断言单例复用）。</summary>
    internal void ShowLog()
    {
        // v1.9：复用单例（旧实现每点一次 new 一个，窗口越积越多）
        _logForm ??= new LogForm();
        ShowOwned(_logForm);
    }

    /// <summary>以主窗体为 Owner 非模态显示（v1.9）：Form.Show(owner) 实为模态——对已可见窗体
    /// 二次调用会抛「不能显示为模式对话框」，复用单例后必须走 Owner+Show 组合，也与托盘入口口径一致。</summary>
    private void ShowOwned(Form form)
    {
        form.Owner ??= this;
        if (!form.Visible)
            form.Show();
        form.Activate();
    }

    private void ShowResults()
    {
        if (_orchestrator is null)
        {
            Info("当前没有运行中的同步任务数据。");
            return;
        }
        _resultForm ??= new SyncResultForm(_orchestrator);
        ShowOwned(_resultForm);
    }

    /// <summary>找回旧文件窗口（v1.9，原名历史版本）：浏览该任务的旧版存档、还原、另存、打开所在文件夹。</summary>
    internal void ShowHistory()
    {
        var name = SelectedTaskName();
        if (name is null) { Info("请先在列表中点选一个任务，再找回它的旧文件。"); return; }
        var config = _configs.FirstOrDefault(c => c.Name == name);
        if (config is null) return;
        var runner = _orchestrator?.Find(name);
        ShowOwned(new HistoryForm(config.Name, Path.Combine(AppPaths.StateDir, "history"), config.LocalPath, config.RemotePath,
            restoreTrigger: runner is null ? null : (folder, asOf) => runner.TryRestoreHistory(folder, asOf),   // v2.0.0 S2-c：文件夹时间点还原交通道串行执行
            restoreVersionTrigger: runner is null ? null : v => runner.TryRestoreVersion(v),   // v2.0.1：单版本还原同一条路径
            restoreInProgress: runner is null ? null : () => runner.IsRestorePendingOrRunning,   // v2.0.3：按钮切成「取消还原」
            cancelRestoreTrigger: runner is null ? null : () => runner.TryCancelRestore(),
            log: _log));
    }

    /// <summary>全量内容校验（v2.0.0 S4，仅手动触发；v2.2.0 入口从工具条挪进「更多 ▾」）：确认代价后交通道执行——
    /// 把两端元数据一致的文件各读一遍比对内容，发现「大小和修改时间都没变」的偏差并按语义修复。
    /// 排队/进行中菜单项禁用，取消入口在详情面板（<see cref="ClickCancelVerify"/>）。</summary>
    private void VerifyContentSelected()
    {
        var runner = SelectedRunner();
        if (runner is null) { Info("请先在列表中点选一个任务，再做内容校验。"); return; }
        if (runner.IsVerifyPendingOrRunning)
        {
            Info("这个任务正在做内容校验。想停下来，请在下面的详情里点「取消校验」。");
            return;
        }
        var confirm = Confirm(
            $"对任务「{runner.Name}」做内容校验？\n\n" +
            "把两边的文件各读一遍、逐个比对内容，找出「大小和修改时间都没变、内容却不一样」的文件并修好。\n" +
            "文件多的时候要跑很久，网络盘上更久。校验期间先不同步，想停就点下面详情里的「取消校验」。\n\n" +
            "确定现在开始吗？",
            "内容校验");
        if (!confirm) return;
        if (!runner.TryVerifyContentNow())
            Info("任务已暂停或已停止，请先恢复后再做内容校验。");
        UpdateVerifyState();
    }

    /// <summary>详情面板的「取消校验」（v2.2.0 从工具条挪来，v2.0.1 首次提供取消入口——百万文件级的校验以小时计，
    /// 点错了不该只能等它跑完）：只在校验排队/进行中出现，紧挨着它要中止的那条校验进度。</summary>
    internal void ClickCancelVerify()
    {
        if (TrackedRunner() is { IsVerifyPendingOrRunning: true } runner)
        {
            var cancel = Confirm(
                $"取消任务「{runner.Name}」的内容校验？\n\n" +
                "校验马上停下，同步照常继续。这次已经发现的偏差先不修复，下次校验时会重新发现并修复。",
                "取消校验");
            if (cancel && !runner.TryCancelVerify())
                Info("校验已经结束，不用取消。");
        }
        UpdateDetails();
    }

    /// <summary>「更多 ▾」里的「内容校验…」：校验排队中/执行中禁用——同一任务不重复发起，取消走详情面板。</summary>
    private void UpdateVerifyState()
        => _miVerify.Enabled = SelectedRunner() is not { IsVerifyPendingOrRunning: true };

    internal bool VerifyMenuItemEnabled => _miVerify.Enabled;

    // ---------- 数据 ----------

    private List<SyncTaskConfig> LoadConfigs() => _configs = TaskConfigStore.Load(AppPaths.ConfigPath);

    /// <summary>保存配置。返回是否成功（v1.8.1）：写盘失败（磁盘满/只读/被占用）时弹窗说明并
    /// 返回 false——旧实现只写文件日志，对话框已关闭、任务无变化，界面零反馈；调用方据此
    /// 跳过重载，缓存回读磁盘现状保持一致。</summary>
    private bool SaveConfigWith(Func<List<SyncTaskConfig>, bool> mutate)
    {
        var configs = LoadConfigs();
        if (!mutate(configs)) return false;
        try
        {
            TaskConfigStore.Save(AppPaths.ConfigPath, configs);
        }
        catch (Exception ex)
        {
            UiError.Show(this, _log, "保存任务配置失败，任务未变更", ex);
            LoadConfigs();   // 回读磁盘现状：缓存不得停留在未写成功的清单上
            return false;
        }
        _configs = configs;   // 保存后同步缓存：定时刷新不再重读 tasks.json
        return true;
    }

    /// <summary>状态图标：运行中=蓝色箭头，暂停=黄色双竖条，已停止=灰色圆圈，异常/无法启动=红圈叹号（与状态文字同行互补）。</summary>
    internal static string StateIconKey(SyncTaskConfig config, SyncTaskState state, string? taskError = null)
    {
        if (!config.Enabled) return "stopped";
        if (taskError is not null) return "error";
        return state switch
        {
            SyncTaskState.Paused => "paused",
            SyncTaskState.Error => "error",
            _ => "run",   // 等待文件变化 / 同步中都属于运行中
        };
    }

    private static ImageList CreateStateImageList()
    {
        var list = new ImageList { ImageSize = new Size(16, 16), ColorDepth = ColorDepth.Depth32Bit };
        list.Images.Add("run", DrawIcon(g =>
        {
            using var b = new SolidBrush(UiTheme.Accent);   // 强调绿箭头（运行中）
            g.FillPolygon(b, [new Point(4, 3), new Point(13, 8), new Point(4, 13)]);
        }));
        list.Images.Add("paused", DrawIcon(g =>
        {
            using var b = new SolidBrush(UiTheme.Warning);   // 警告橙双竖条（已暂停）
            g.FillRectangle(b, 4, 3, 3, 10);
            g.FillRectangle(b, 9, 3, 3, 10);
        }));
        list.Images.Add("stopped", DrawIcon(g =>
        {
            using var b = new SolidBrush(UiTheme.TextSecondary);
            g.FillEllipse(b, 2, 2, 12, 12);                                   // 灰色圆圈（已禁用——旧红圈与灰字自相矛盾）
        }));
        list.Images.Add("error", DrawIcon(g =>
        {
            using var b = new SolidBrush(UiTheme.Error);
            g.FillEllipse(b, 2, 2, 12, 12);
            using var w = new SolidBrush(Color.White);
            g.FillRectangle(w, 7, 4, 2, 5);
            g.FillEllipse(w, 7, 10, 2, 2);                                    // 红圈白叹号（异常/配置错误）
        }));
        return list;
    }

    private static Bitmap DrawIcon(Action<Graphics> draw)
    {
        var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        draw(g);
        return bmp;
    }

    // ---------- 状态呈现（纯函数，测试锁定） ----------

    /// <summary>待重试行的警告橙：绿箭/红圈之外的第三种状态——上轮有失败动作、已进入自动重试节奏。</summary>
    internal static readonly Color RetryOrange = UiTheme.Warning;

    /// <summary>状态列文本。空闲但上轮有失败动作 → 追加「（N 项待重试）」：
    /// 失败只存在于红色清单框时，任务行仍显示绿箭+等待，用户一瞥之下会误以为一切正常（v1.6.0 评估）。
    /// 计数优先取轮摘要（精确、无 60 条上限截断），无摘要时退回实时清单。</summary>
    internal static string StatusCellText(SyncTaskConfig config, SyncTaskStatus? status, string? taskError = null)
    {
        if (!config.Enabled) return "已禁用";
        if (taskError is not null) return TaskErrorStatusText(taskError);
        var state = status?.State ?? SyncTaskState.Idle;
        if (state == SyncTaskState.Idle)
        {
            var pending = PendingRetryCount(status);
            if (pending > 0)
                return $"{StateName(state)}（{pending} 项待重试）";
        }
        return StateName(state);
    }

    /// <summary>待重试动作数：轮摘要的 Failed 为准（精确），无摘要时用实时失败清单。</summary>
    private static int PendingRetryCount(SyncTaskStatus? status)
    {
        var fromSummary = status?.LastSummary?.Failed ?? 0;
        return fromSummary > 0 ? fromSummary : status?.Live?.Failures.Count ?? 0;
    }

    /// <summary>行前景色：禁用=次文字灰、错误/无法启动=错误红、空闲有失败待重试=警告橙；null=默认色。</summary>
    internal static Color? RowColor(SyncTaskConfig config, SyncTaskStatus? status, string? taskError = null)
    {
        if (!config.Enabled) return UiTheme.TextSecondary;
        if (taskError is not null) return UiTheme.Error;
        return status?.State switch
        {
            SyncTaskState.Error => UiTheme.Error,
            SyncTaskState.Idle when PendingRetryCount(status) > 0 => RetryOrange,
            _ => null,
        };
    }

    private static string ModeName(SyncMode mode) => mode switch
    {
        SyncMode.Bidirectional => "双向同步",
        SyncMode.ToLocal => "本地同步（远→本）",
        SyncMode.ToRemote => "远程同步（本→远）",
        _ => mode.ToString(),
    };

    /// <summary>状态列宽度：按最长可能文案的实际渲染宽度度量（不凭估算坐标）。
    /// v1.6.0 的「N 项待重试」在旧 90px 固定列里数字被完全截掉（实际渲染需 155~190px）。</summary>
    private static int StatusColumnWidth(Font font)
        => Math.Max(90, TextRenderer.MeasureText("等待文件变化（9999 项待重试）", font,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + 12);

    /// <summary>进度列最大可能文案（列宽按它实测）。</summary>
    internal const string ProgressColumnSample = "42% · 999.9/999.9 GB";

    /// <summary>任务列表列宽方案（v1.8.1，纯函数；v2.1 B3 增加「进度」列）：固定列按实际渲染度量。
    /// 状态/上次同步/进度三列在最小窗口宽下也完整可见；剩余宽度先保证任务名（下限 55）与模式（下限 70），
    /// 再两列路径平分（最小窗口宽下会压到约 40px，靠悬浮提示看全文——旧版 60 下限在七列下放不下）。</summary>
    internal static int[] ComputeColumnWidths(int clientWidth, Font font)
    {
        int Fixed(string text) => TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + 12;
        var fullNameWidth = 96;   // 空间充足时的任务名列宽（无自然上限：固定值+悬浮提示，v1.7.3）
        var fullModeWidth = Fixed("本地同步（远→本）");
        var statusWidth = StatusColumnWidth(font);
        var lastSyncWidth = Math.Max(Fixed("上次同步"), Fixed("2000-01-01 00:00:00"));
        var progressWidth = Math.Max(Fixed("进度"), Fixed(ProgressColumnSample));

        var remaining = clientWidth - SystemInformation.VerticalScrollBarWidth - statusWidth - lastSyncWidth - progressWidth;
        var nameWidth = Math.Min(fullNameWidth, Math.Max(55, remaining - fullModeWidth - 120));
        remaining -= nameWidth;
        var modeWidth = Math.Min(fullModeWidth, Math.Max(70, remaining - 80));
        remaining -= modeWidth;
        var pathWidth = Math.Max(0, remaining / 2);
        return [nameWidth, modeWidth, pathWidth, pathWidth, statusWidth, lastSyncWidth, progressWidth];
    }

    /// <summary>v2.1 B3：任务列表「进度」列文本（纯函数）。
    /// 同步中且有总量 →「42% · 1.2/2.9 GB」；同步中无总量 →「同步中」；其余 →「—」。</summary>
    internal static string FormatProgressCell(SyncTaskStatus? status)
    {
        if (status?.State != SyncTaskState.Syncing) return "—";
        var live = status.Live ?? LiveProgress.Empty;
        if (live.BytesTotal > 0 && live.BytesDone >= 0)
        {
            var pct = (int)Math.Clamp(live.BytesDone * 100 / live.BytesTotal, 0, 100);
            return $"{pct}% · {FormatSizePair(live.BytesDone, live.BytesTotal)}";
        }
        if (live.Total > 0)
        {
            var pct = (int)Math.Clamp(live.Done * 100L / live.Total, 0, 100);
            return $"{pct}% · {live.Done}/{live.Total}";
        }
        return "同步中";
    }

    /// <summary>共享单位的字节对（设计样例「1.2/2.9 GB」）。</summary>
    internal static string FormatSizePair(long done, long total)
    {
        if (total >= 1L << 30) return $"{done / (double)(1L << 30):0.0}/{total / (double)(1L << 30):0.0} GB";
        if (total >= 1L << 20) return $"{done / (double)(1L << 20):0.0}/{total / (double)(1L << 20):0.0} MB";
        if (total >= 1L << 10) return $"{done / 1024.0:0.0}/{total / 1024.0:0.0} KB";
        return $"{done}/{total} B";
    }

    internal static string FormatBytesCompact(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };

    private void ApplyColumnWidths()
    {
        var widths = ComputeColumnWidths(_list.ClientSize.Width, _list.Font);
        // BeginUpdate/EndUpdate 这一层不能省（v1.9.1）：原生 ListView 处理窗口缩放时先按「旧列宽」判定内容更宽、
        // 弹出横向滚动条，之后改列宽它不会自行收起，要等下一次定时刷新才消失。收尾的 EndUpdate 让它当场按新列宽重算。
        _list.BeginUpdate();
        try
        {
            for (var i = 0; i < widths.Length && i < _list.Columns.Count; i++)
                _list.Columns[i].Width = widths[i];
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private static string StateName(SyncTaskState state) => state switch
    {
        SyncTaskState.Idle => "等待文件变化",
        SyncTaskState.Syncing => "同步中",
        SyncTaskState.Paused => "已暂停",
        SyncTaskState.Error => "错误（重试中）",
        _ => state.ToString(),
    };

    /// <summary>任务列表控件（测试访问勾选/选中状态）。</summary>
    internal ListView TaskList => _list;

    /// <summary>冲突表网格（测试访问行数据与可见性）。</summary>
    internal DataGridView ConflictGrid => _conflictGrid;

    /// <summary>日志框/失败卡片可见性（测试断言空块折叠）。</summary>
    internal bool DetailLogVisible => _detailLog.Visible;

    internal bool DetailFailuresVisible => _failureGrid.Visible;

    /// <summary>v2.1 B4：失败卡片摘要与网格（测试断言行数据）。</summary>
    internal string FailureSummaryText => _failureSummary.Text;

    internal DataGridView FailureGrid => _failureGrid;

    /// <summary>详情面板「立即重试 / 重试还原」按钮可见性：有读不出来的目录/失败动作或还原待重试、且当前不在同步中。</summary>
    internal bool RescanButtonVisible => _btnRescan.Visible;

    /// <summary>详情面板头部文本（测试断言占位符/摘要切换）。</summary>
    internal string DetailHeaderText => _detailHeader.Text;

    internal string DetailCurrentText => _detailCurrent.Text;

    internal string DetailInfoText => _detailInfo.Text;

    internal string RescanButtonTextForTest => _btnRescan.Text;

    // ---------- 悬浮显示（v1.7.3） ----------

    /// <summary>
    /// 任务列表单元格的悬浮文本：返回鼠标所在单元格的完整内容；单元格内容完整可见、
    /// 或鼠标不在任何单元格上时返回 null（不提示——重复显示已经看得见的文字只是干扰）。
    /// </summary>
    internal static string? ListTooltipFor(ListView list, Point location)
    {
        var hit = list.HitTest(location);
        var cell = hit.SubItem;
        if (cell is null || hit.Item is null || string.IsNullOrEmpty(cell.Text)) return null;

        var index = hit.Item.SubItems.IndexOf(cell);
        var column = list.Columns[index];
        // 第一列前面有复选框和状态图标，其余列只有左右内边距。宽度宁可多算一点：
        // 临界宽度的单元格多出一次提示无害，少算则会漏掉真正被截断的
        var reserved = index == 0
            ? 4 + (list.CheckBoxes ? 16 + 4 : 0) + (list.SmallImageList?.ImageSize.Width ?? 0) + 8
            : 10;
        var needed = TextRenderer.MeasureText(cell.Text, list.Font,
            new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        return needed > column.Width - reserved ? cell.Text : null;
    }

    private void ShowListTooltip(Point location)
    {
        var text = ListTooltipFor(_list, location);
        if (text == _listTipText) return;   // 同一单元格内移动：不重复设置（重复设置会让提示闪烁）
        _listTipText = text;
        _listTip.SetToolTip(_list, text);
    }

    /// <summary>单行标签放不下时才挂悬浮全文。</summary>
    private static void SyncTip(ToolTip tip, Label label)
        => tip.SetToolTip(label, Overflows(label) ? label.Text : null);

    private static bool Overflows(Label label)
        => !string.IsNullOrEmpty(label.Text) && label.PreferredWidth > label.ClientSize.Width - label.Padding.Horizontal;

    internal string ListTooltipText => _listTip.GetToolTip(_list);

    internal bool DetailHeaderOverflows => Overflows(_detailHeader);

    internal string DetailHeaderTip => _detailTip.GetToolTip(_detailHeader);

    internal string DetailCurrentTip => _detailTip.GetToolTip(_detailCurrent);

    /// <summary>详情头部标签的高度（高 DPI 缩放测试断言用）。</summary>
    internal int DetailHeaderHeight => _detailHeader.Height;

    internal Font DetailHeaderFont => _detailHeader.Font;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _listTip.Dispose();
            _detailTip.Dispose();
            _moreMenu.Dispose();   // 「更多 ▾」弹出菜单不是窗体子控件，不会随窗体一起释放
        }
        base.Dispose(disposing);
    }

    /// <summary>整窗截图留档（交付前自检；离屏窗体同样有效）。</summary>
    internal void CaptureScreenshot(string path)
    {
        var wasVisible = Visible;
        var originalLocation = Location;
        if (!wasVisible)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-20000, -20000);
            Visible = true;                    // 离屏显示一帧：子控件完成实际布局与绘制，不打扰桌面
            Application.DoEvents();
        }
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        if (!wasVisible)
        {
            Visible = false;
            Location = originalLocation;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    private static string UiStatePath => Path.Combine(AppPaths.Root, "ui-state.json");

    private static HashSet<string> LoadCheckedNames()
    {
        try
        {
            if (!File.Exists(UiStatePath)) return [];
            var doc = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(
                File.ReadAllText(UiStatePath));
            return doc is not null && doc.TryGetValue("checked", out var names) ? [.. names] : [];
        }
        catch
        {
            return [];   // 状态读取失败按无勾选处理
        }
    }

    private void SaveCheckedNames()
    {
        try
        {
            var names = _list.CheckedItems.Cast<ListViewItem>().Select(i => i.Text).ToArray();
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(UiStatePath,
                System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string[]> { ["checked"] = names }));
        }
        catch
        {
            // 状态保存尽力而为，不影响同步
        }
    }

    private void RefreshRows() => RefreshRows(_configs);

    internal void RefreshRows(IReadOnlyList<SyncTaskConfig> configs)
    {
        _configs = [.. configs];   // 显式传入（测试/初始）也同步缓存

        // 勾选/选中目标名（跨启动记忆语义保持不变）
        HashSet<string> checkedNames;
        if (_firstRestore && _checkedNames.Count > 0 && configs.Count > 0)
        {
            checkedNames = _checkedNames;
            _firstRestore = false;
        }
        else
        {
            checkedNames = _list.CheckedItems.Cast<ListViewItem>()
                .Select(i => i.Text).ToHashSet(StringComparer.Ordinal);
        }
        var selectedName = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Text : null;

        _list.BeginUpdate();
        try
        {
            // 原地更新：按任务名匹配既有行增删改，绝不 Clear 重建——每秒重建会
            // 重触发 ItemChecked（连带每秒重写 ui-state.json）、抹掉滚动位置（v1.2/v1.7 两轮实测教训）
            for (var i = _list.Items.Count - 1; i >= 0; i--)
            {
                if (!configs.Any(c => c.Name == _list.Items[i].Text))
                    _list.Items.RemoveAt(i);
            }
            foreach (var config in configs)
            {
                var runner = _orchestrator?.Find(config.Name);
                var status = runner?.Status;
                var taskError = TaskErrorForName(config.Name, config);
                ListViewItem? item = null;
                for (var i = 0; i < _list.Items.Count; i++)
                {
                    if (_list.Items[i].Text == config.Name) { item = _list.Items[i]; break; }
                }
                if (item is null)
                {
                    item = new ListViewItem(config.Name);
                    for (var s = 0; s < 6; s++) item.SubItems.Add(string.Empty);
                    _list.Items.Add(item);
                }
                item.ImageKey = StateIconKey(config, status?.State ?? SyncTaskState.Idle, taskError);
                item.SubItems[1].Text = ModeName(config.Mode);
                item.SubItems[2].Text = config.LocalPath;
                item.SubItems[3].Text = config.RemotePath;
                item.SubItems[4].Text = StatusCellText(config, status, taskError);
                item.SubItems[5].Text = status?.LastPassAtUtc is null
                    ? "—"
                    : status.LastPassAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                item.SubItems[6].Text = FormatProgressCell(status);
                item.ForeColor = RowColor(config, status, taskError) ?? _list.ForeColor;
                var wantChecked = checkedNames.Contains(config.Name);
                if (item.Checked != wantChecked)
                    item.Checked = wantChecked;   // 仅在变化时设置，刷新期零事件
                if (config.Name == selectedName && !item.Selected)
                    item.Selected = true;
            }
            _statusLabel.Text = BuildStatusText(
                configs.Count,
                configs.Count(c => c.Enabled),
                configs.Count(c => _orchestrator?.Find(c.Name)?.Status.State == SyncTaskState.Syncing),
                configs.Count(c => _orchestrator?.Find(c.Name)?.Status.State == SyncTaskState.Paused),
                configs.Count(c => _orchestrator?.Find(c.Name)?.Status.State == SyncTaskState.Error));
            // v1.8.1：文案与动作取同一个任务（SelectedRunner = 点选优先、勾选回退，与 PauseResumeSelected 同源）
            _btnPauseResume.Text = PauseResumeButtonText(SelectedRunner()?.Status.State ?? SyncTaskState.Idle);
            UpdateVerifyState();
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private static void Info(string message)
        => MessageBox.Show(message, "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);

    // ---------- 实时进度详情面板 ----------

    /// <summary>详情面板刷新（每秒定时 + 点选/勾选切换）。头部一律标注当前任务名，不让用户猜面板在说谁。</summary>
    internal void UpdateDetails()
    {
        UpdateDetailsCore();
        SyncTip(_detailTip, _detailHeader);
        SyncTip(_detailTip, _detailInfo);
        SyncTip(_detailTip, _detailCurrent);
    }

    private void UpdateDetailsCore()
    {
        var runner = TrackedRunner();
        if (runner is null)
        {
            // 没有在跑的任务：情景按钮一律收起
            _btnRescan.Visible = false;
            _btnCancelVerify.Visible = false;
            _rescanRow.Visible = false;
            // v2.0.3：配置无效/启动失败的任务没有 runner，但必须让用户看到「为什么它不动」——
            // 旧实现只显示占位符，任务行还是绿箭+等待文件变化，用户点同步才得到一句模糊提示
            var trackedName = SelectedTaskName();
            var config = trackedName is null ? null : _configs.FirstOrDefault(c => c.Name == trackedName);
            var taskError = trackedName is null ? null : TaskErrorForName(trackedName, config);
            if (config is not null && taskError is not null)
            {
                var errorLabel = TaskErrorStatusText(taskError);
                _detailHeader.Text = $"「{trackedName}」{TaskErrorHeadline(taskError)}";
                _detailCurrent.Text = errorLabel == "配置错误"
                    ? "请点「修改设置」改好后保存（保存时会再检查一次）"
                    : "请点工具条右侧的「更多 ▾」→「运行日志」查看失败原因";
                _detailInfo.Text = "";
                _detailBar.Visible = false;
                _detailLog.Visible = false;
                _failureSummary.Visible = false;
                _failureGrid.Visible = false;
                return;
            }
            _detailHeader.Text = "点选上方任务查看实时进度";
            _detailCurrent.Text = "";
            _detailInfo.Text = "";
            _detailBar.Visible = false;
            _detailLog.Visible = false;      // 空块折叠：不占面板高度（对齐冲突表做法）
            _failureSummary.Visible = false;
            _failureGrid.Visible = false;
            return;
        }

        var status = runner.Status;
        var live = status.Live ?? LiveProgress.Empty;

        // 速度采样（v2.0.0 S5-c）：执行阶段每秒采一个样本；非执行阶段清空——旧样本不再外推
        // 全量内容校验（带总数）也是「逐个文件推进」的阶段：与执行阶段同样采样，信息行才给得出速率和剩余时间
        var verifying = live.Phase == SyncProgressPhase.Diff && live.PhaseTotal > 0;
        if (live.Phase == SyncProgressPhase.Execute)
            _speed.Sample(live.Done, live.BytesDone, live.BytesUp, live.BytesDown);
        else if (verifying)
            _speed.Sample(live.ScannedItems, 0, 0, 0);
        else
            _speed.Reset();

        // v2.1 B3：头部只留「任务名 + 阶段词」，长信息全部下放到进度信息行（旧版全拼一行最小宽被省略）
        _detailHeader.Text = $"「{runner.Name}」" + status.State switch
        {
            SyncTaskState.Error => "错误（自动重试中）",
            SyncTaskState.Paused => "已暂停",
            SyncTaskState.Syncing => live.Phase switch
            {
                SyncProgressPhase.Scan => "扫描中",
                SyncProgressPhase.Diff => "比对校验中",
                _ => "同步中",
            },
            _ => "等待文件变化",
        };

        string? speedText = null, etaText = null;
        if (status.State == SyncTaskState.Syncing && live.Phase == SyncProgressPhase.Scan)
        {
            if (ScanItemsPerSecond(live) is { } rate) speedText = $"{rate:N0} 项/秒";
            if (EstimateScanRemainingSeconds(live) is { } eta) etaText = $"预计剩余{EtaSecondsToText(eta)}";
        }
        else if (status.State == SyncTaskState.Syncing && live.Phase == SyncProgressPhase.Execute)
        {
            if (_speed.Rates() is { } r)
                speedText = $"速度：{r.FilesPerSec:F1} 文件/秒 · 上行 {RateText(r.UpBytesPerSec)} · 下行 {RateText(r.DownBytesPerSec)}";
            double? perSecond = _speed.Rates()?.FilesPerSec;
            if (perSecond is null or <= 0 && live.PassStartedUtc is { } start)
            {
                var seconds = (DateTime.UtcNow - start).TotalSeconds;
                if (seconds >= 1) perSecond = live.Done / seconds;
            }
            if (perSecond is > 0)
            {
                var remaining = (live.Total - live.Done) / perSecond.Value;
                if (remaining >= 0.5) etaText = $"预计剩余{EtaSecondsToText(remaining)}";
            }
        }
        else if (verifying)
        {
            double? rate = _speed.Rates()?.FilesPerSec;
            if (rate is null or <= 0 && live.PassStartedUtc is { } start)
            {
                var seconds = (DateTime.UtcNow - start).TotalSeconds;
                if (seconds >= 2) rate = live.ScannedItems / seconds;
            }
            if (rate is > 0)
            {
                speedText = $"{rate:N0} 个/秒";
                var eta = Math.Max(0, live.PhaseTotal - live.ScannedItems) / rate.Value;
                if (eta >= 1) etaText = $"预计剩余{EtaSecondsToText(eta)}";
            }
        }
        _detailInfo.Text = BuildProgressInfo(status, speedText, etaText);

        // 当前项行
        _detailCurrent.Text = status.State == SyncTaskState.Syncing && !string.IsNullOrEmpty(live.CurrentItem)
            ? live.Phase switch
            {
                SyncProgressPhase.Scan => $"正在扫描：{Tail(live.CurrentItem, 60)}",
                SyncProgressPhase.Diff => $"正在校验：{Tail(live.CurrentItem, 60)}",
                _ => $"正在处理：{Tail(live.CurrentItem, 60)}",
            }
            : "";

        // v2.1 B3：进度条三阶段常驻——扫描/比对（无总量）= 不确定流动；执行/校验（有总量）= 实比；空闲保留上轮值
        _detailBar.Visible = true;
        if (status.State is SyncTaskState.Error or SyncTaskState.Paused)
        {
            _detailBar.Indeterminate = false;   // 保留上轮值
        }
        else if (status.State == SyncTaskState.Syncing
                 && (live.Phase == SyncProgressPhase.Scan
                     || (live.Phase == SyncProgressPhase.Diff && live.PhaseTotal <= 0)))
        {
            _detailBar.Indeterminate = true;
        }
        else
        {
            _detailBar.Indeterminate = false;
            long max = 0, val = 0;
            if (live.Phase == SyncProgressPhase.Execute && live.BytesTotal > 0)
            {
                max = live.BytesTotal;
                val = live.BytesDone;
            }
            else if (live.Phase == SyncProgressPhase.Execute && live.Total > 0)
            {
                max = live.Total;
                val = live.Done;
            }
            else if (verifying)
            {
                max = live.PhaseTotal;
                val = live.ScannedItems;
            }
            else if (live.BytesTotal > 0)
            {
                max = live.BytesTotal;
                val = live.BytesDone;
            }
            else if (live.Total > 0)
            {
                max = live.Total;
                val = live.Done;
            }
            if (max > 0)
            {
                _detailBar.Maximum = max;
                _detailBar.Value = Math.Clamp(val, 0, max);
            }
        }

        // 完成后展示上一轮完整动作清单（每轮整份替换，天然无重复）；进行中用滚动日志。
        // 空块折叠：无内容时隐藏（AutoSize 行随之塌缩，把高度让给任务列表）
        var logText = string.Join(Environment.NewLine,
            live.LastLog is { Count: > 0 } ? live.LastLog : live.RecentLog);
        _detailLog.Visible = logText.Length > 0;
        if (_detailLog.Text != logText)
        {
            _detailLog.Text = logText;
            _detailLog.SelectionStart = _detailLog.TextLength;
            _detailLog.ScrollToCaret();
        }

        // 冲突表：上一轮有冲突才显示；引用不变不重绑（避免每秒闪烁）
        var conflicts = live.LastConflicts ?? [];
        _conflictGrid.Visible = conflicts.Count > 0;
        if (conflicts.Count > 0 && !ReferenceEquals(_boundConflicts, conflicts))
        {
            _boundConflicts = conflicts;
            BindConflicts(conflicts);
        }
        if (conflicts.Count == 0) _boundConflicts = null;

        // v2.1 B4：失败卡片——摘要行 + 按钮行 + 三列网格（位置/原因/建议），空块折叠
        var failureRows = BuildFailureCardRows(live, out var hiddenFailures);
        var summaryText = BuildFailureSummary(live);
        _failureSummary.Visible = failureRows.Count > 0;
        if (_failureSummary.Text != summaryText) _failureSummary.Text = summaryText;
        _failureGrid.Visible = failureRows.Count > 0;
        var failureSig = string.Join("§", failureRows.Select(r => $"{r.Location}|{r.Reason}|{r.Advice}")) + $"#{hiddenFailures}";
        if (failureSig != _failureSig)
        {
            _failureSig = failureSig;
            _failureGrid.Rows.Clear();
            foreach (var row in failureRows)
                _failureGrid.Rows.Add(row.Location, row.Reason, row.Advice);
            if (hiddenFailures > 0)
                _failureGrid.Rows.Add($"另有 {hiddenFailures} 个", "未在列表中显示", "完整内容见日志文件");
        }
        // v2.0.3：最近一次还原有失败文件时按钮变成「重试还原」（失败清单可能被后续无关轮次清空，
        // 但失败还原仍可重试）；同步进行中不显示——通道进行中的点击只会排到收尾之后，看着像没反应
        var retryRestore = runner.HasFailedRestoreToRetry;
        _btnRescan.Text = RescanButtonText(retryRestore);
        var showRescan = (failureRows.Count > 0 || retryRestore) && status.State != SyncTaskState.Syncing;
        // v2.2.0：「取消校验」与校验进度同在——校验排队/进行中才出现，结束即收起
        var showCancelVerify = runner.IsVerifyPendingOrRunning;
        // 先放行按钮行再设置行内按钮：行不可见时设子控件可见，读回来的可见性恒为 false（含父链）
        _rescanRow.Visible = showRescan || showCancelVerify;
        _btnRescan.Visible = showRescan;
        _btnCancelVerify.Visible = showCancelVerify;
    }

    /// <summary>v2.1 B4：失败卡片的一行（位置 / 原因 / 建议）。</summary>
    internal sealed record FailureCardRow(string Location, string Reason, string Advice);

    /// <summary>失败卡片数据源（纯函数）：读不出来的目录在前（整段子树未处理面更大），暂时读不了的文件
    /// 次之，失败动作在后；最多 200 行，超出部分经 <paramref name="hidden"/> 返回。</summary>
    internal static List<FailureCardRow> BuildFailureCardRows(LiveProgress live, out int hidden, int maxRows = 200)
    {
        var rows = new List<FailureCardRow>();
        foreach (var e in live.ScanErrors ?? [])
            rows.Add(new FailureCardRow(
                $"【{(e.OnLocalSide ? "本地" : "远程")}】{e.RelPath}",
                e.Reason,
                "检查该目录的访问权限与网络盘连接，恢复后自动重试；也可点『立即重试』"));
        foreach (var path in live.UnknownFiles ?? [])
            rows.Add(new FailureCardRow(
                path,
                "文件暂时读不了（被占用等），本轮未同步、基线未动",
                "关闭正在使用该文件的程序，稍后自动重试"));
        foreach (var f in live.Failures)
            rows.Add(new FailureCardRow(
                f.Action.RelPath,
                f.Reason,
                f.Advice ?? "打开『运行日志』查看详情，排除后点『立即重试』"));
        hidden = Math.Max(0, rows.Count - maxRows);
        if (hidden > 0) rows = rows.Take(maxRows).ToList();
        return rows;
    }

    /// <summary>失败卡片摘要行（纯函数）：⚠ N 项待处理 · 下次自动重试提示。</summary>
    internal static string BuildFailureSummary(LiveProgress live)
    {
        var total = (live.ScanErrors?.Count ?? 0) + (live.UnknownFiles?.Count ?? 0) + live.Failures.Count;
        if (total == 0) return "";
        var hint = string.IsNullOrEmpty(live.NextRetryHint) ? "" : " · " + live.NextRetryHint;
        return $"⚠ {total} 项待处理{hint}";
    }

    /// <summary>把一批冲突填进冲突表。每轮同步最多绑定一次（引用不变不重绑，见 UpdateDetailsCore）。</summary>
    internal void BindConflicts(IReadOnlyList<ConflictResult> conflicts)
    {
        _conflictGrid.SuspendLayout();
        _conflictGrid.Rows.Clear();
        foreach (var c in conflicts)
        {
            _conflictGrid.Rows.Add(
                c.RelPath,
                c.Reason,
                $"保留{c.WinnerSide}的版本（{c.WinnerTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm} 修改）",
                c.ConflictCopy is null ? "无旧版" : $"{c.LoserSide}的旧版已另存为 {c.ConflictCopy}",
                c.Synced ? "两端已一致" : "还在处理");
        }
        _conflictGrid.ResumeLayout();
    }

    private static string FormatTime(DateTime? utc)
        => utc is null ? "尚无" : utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>
    /// 底部状态栏文案。措辞与任务列表的状态列完全一致（Idle=等待文件变化），
    /// 「运行中/同步中」只用于正在执行同步的任务——同一状态不得出现两种说法
    /// （实测反馈：状态列"空闲"与底部"等待文件变化"被用户理解为两种状态在交替）。
    /// </summary>
    public static string BuildStatusText(int total, int enabled, int syncing, int paused, int errors)
    {
        var idle = Math.Max(0, enabled - syncing - paused - errors);
        var parts = new List<string>();
        if (syncing > 0) parts.Add($"{syncing} 个同步中");
        if (paused > 0) parts.Add($"{paused} 个已暂停");
        if (errors > 0) parts.Add($"{errors} 个异常重试中");
        if (idle > 0) parts.Add($"{idle} 个等待文件变化");
        if (syncing + paused + errors == 0 && enabled == 0) parts.Add("尚无启用中的任务");
        parts.Add($"已启用 {enabled}/{total}");
        return string.Join("　", parts);
    }

    /// <summary>暂停状态下点「立即同步」的提示措辞（锁定用）。</summary>
    public static string PausedSyncHint(string taskName)
        => $"任务「{taskName}」已暂停，请先点「恢复」后再立即同步。";

    private static string Tail(string text, int maxLength)
        => text.Length <= maxLength ? text : "…" + text[^maxLength..];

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

    /// <summary>v2.1 B3：详情面板进度信息行文本（纯函数，测试锁定）。
    /// 执行=已完成 N/M · 百分比 · 字节/字节 · 速度 · 剩余；扫描=已扫描 N 项 · 速率 · 剩余；
    /// 内容校验=已校验 N/M 个文件；空闲=上轮摘要。</summary>
    internal static string BuildProgressInfo(SyncTaskStatus status, string? speedText = null, string? etaText = null)
    {
        var live = status.Live ?? LiveProgress.Empty;
        string WithExtra(string text)
        {
            if (!string.IsNullOrEmpty(speedText)) text += " · " + speedText;
            if (!string.IsNullOrEmpty(etaText)) text += " · " + etaText;
            return text;
        }

        switch (status.State)
        {
            case SyncTaskState.Error:
                return string.IsNullOrEmpty(status.LastError) ? "通道错误，正在自动重试" : status.LastError!;
            case SyncTaskState.Paused:
                return "已暂停";
            case SyncTaskState.Syncing:
                if (live.Phase == SyncProgressPhase.Scan)
                    return WithExtra($"已扫描 {Math.Max(0, live.ScannedItems):N0} 项");
                if (live.Phase == SyncProgressPhase.Diff && live.PhaseTotal > 0)
                    return WithExtra($"全量内容校验：已校验 {Math.Max(0, live.ScannedItems):N0}/{Math.Max(0, live.PhaseTotal):N0} 个文件");
                if (live.Phase == SyncProgressPhase.Diff)
                    return WithExtra($"比对校验中：已校验 {Math.Max(0, live.ScannedItems):N0} 个文件");
                if (live.Total > 0)
                {
                    var parts = new List<string> { $"已完成 {live.Done}/{live.Total}" };
                    var hasBytes = live.BytesTotal > 0;
                    var pct = hasBytes
                        ? (int)Math.Clamp(live.BytesDone * 100 / live.BytesTotal, 0, 100)
                        : (int)Math.Clamp(live.Done * 100L / Math.Max(1, live.Total), 0, 100);
                    parts.Add($"{pct}%");
                    if (hasBytes) parts.Add($"{FormatBytesCompact(live.BytesDone)} / {FormatBytesCompact(live.BytesTotal)}");
                    return WithExtra(string.Join(" · ", parts));
                }
                return WithExtra("同步中");
            default:
                var summary = status.LastSummary;
                if (summary is null && live.Total <= 0) return "尚无同步记录";
                var elapsedText = live.PassStartedUtc is not null && live.PassEndedUtc is not null
                    ? $"，用时 {(live.PassEndedUtc.Value - live.PassStartedUtc.Value).TotalSeconds:F1} 秒"
                    : "";
                var scanNote = summary?.ScanNote is { } note ? note + "。" : "";
                var bytesText = live.BytesDone > 0 ? $"，共 {FormatBytes(live.BytesDone)}" : "";
                var summaryText = summary is null
                    ? ""
                    : $"（复制 {summary.Copied}，删除 {summary.Deleted}，改名 {summary.Renamed}，冲突 {summary.Conflicts}，失败 {summary.Failed}）";
                return $"{scanNote}上轮同步：完成 {live.Done}/{live.Total}{elapsedText}{bytesText}{summaryText}　最近同步：{FormatTime(status.LastPassAtUtc)}";
        }
    }

    private static string RateText(double bytesPerSecond)
        => bytesPerSecond > 0 ? FormatBytes((long)bytesPerSecond) + "/s" : "—";

    /// <summary>内容校验阶段的头部文案（纯函数，测试锁定）：总数、速率、剩余时间都齐全。</summary>
    public static string BuildVerifyHead(int done, int total, double? filesPerSecond, double? etaSeconds)
    {
        var head = $"全量内容校验：已校验 {Math.Max(0, done):N0}/{Math.Max(0, total):N0} 个文件";
        if (filesPerSecond is { } rate && rate > 0) head += $"（{rate:N0} 个/秒）";
        if (etaSeconds is { } eta && eta >= 1) head += $"，预计剩余{EtaSecondsToText(eta)}";
        return head;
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
