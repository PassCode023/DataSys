using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Scan;

namespace DataSys.App.UI;

/// <summary>任务编辑对话框。TableLayoutPanel 网格布局，杜绝重叠；标签 AutoSize 按实际渲染宽度排布。</summary>
public sealed class TaskEditDialog : Form
{
    private readonly TextBox _name = new() { Dock = DockStyle.Fill };
    private readonly ComboBox _mode = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _localPath = new() { Dock = DockStyle.Fill, AutoSize = false };
    private readonly TextBox _remotePath = new() { Dock = DockStyle.Fill, AutoSize = false };
    private readonly CheckBox _enabled = new() { Text = "启用任务", Checked = true, AutoSize = true };
    private readonly CheckBox _verifyAfterCopy = new() { Text = "复制后校验哈希（防传输损坏）", Checked = true, AutoSize = true };
    private readonly CheckBox _enableHistory = new() { Text = "保留历史版本（覆盖/删除前自动存档）", Checked = true, AutoSize = true };
    private readonly NumericUpDown _debounce = new()
    {
        Minimum = 100, Maximum = 60_000, Increment = 100, Value = 1000,
        Dock = DockStyle.Fill,
    };
    private readonly NumericUpDown _poll = new()
    {
        Minimum = 1, Maximum = 3600, Value = 30, Dock = DockStyle.Fill,
    };
    private readonly NumericUpDown _speedLimit = new()
    {
        Minimum = 0, Maximum = 1_048_576, Value = 0, Dock = DockStyle.Fill,
    };
    private readonly NumericUpDown _histVersions = new()
    {
        Minimum = 1, Maximum = 1000, Value = 10, Dock = DockStyle.Fill,
    };
    private readonly NumericUpDown _histDays = new()
    {
        Minimum = 1, Maximum = 3650, Value = 90, Dock = DockStyle.Fill,
    };
    private readonly TextBox _exclude = new()
    {
        Multiline = true, Height = 88, Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Vertical,
    };
    private readonly Button _btnTest = new() { Text = "测试连接", AutoSize = true };
    private readonly Button _btnOk = new() { Text = "确定", AutoSize = true };
    private readonly Button _btnCancel = new() { Text = "取消", AutoSize = true };

    /// <summary>编辑后的配置（DialogResult.OK 时有效）。</summary>
    public SyncTaskConfig Config { get; private set; }

    public TaskEditDialog(SyncTaskConfig? existing = null)
    {
        Config = existing ?? new SyncTaskConfig("新任务", SyncMode.Bidirectional, "", "");

        Text = existing is null ? "新增同步任务" : $"编辑任务：{existing.Name}";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        // v1.7.4：压缩到 1080p@150%（逻辑工作区高 688）放得下——旧 690 高时底部按钮行被挤出屏幕。
        // 压缩点：排除规则框 88→64 行高、行内边距收紧
        MinimumSize = new Size(620, 648);   // 固定尺寸对话框：最小=自身（外框 687 ≤ 1080p@150% 预算 688）
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(620, 648);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）

        _mode.Items.AddRange(
        [
            "双向同步（两端互传）",
            "本地同步（远→本，本地变动不影响远程）",
            "远程同步（本→远，远程变动不影响本地）",
        ]);

        LoadFromConfig();

        // 主网格：标签列 AutoSize + 输入列 Fill
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Padding = new Padding(12),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        AddRow(grid, "任务名：", _name);
        AddRow(grid, "同步模式：", _mode);
        AddRow(grid, "本地路径：", PathRow(_localPath, browseLocal: true));
        AddRow(grid, "远程路径：", PathRow(_remotePath, browseLocal: false));
        AddRow(grid, "", _enabled);
        AddRow(grid, "变动防抖（毫秒）：", _debounce);
        AddRow(grid, "轮询对账（秒）：", _poll);
        AddRow(grid, "限速（KB/秒，0=不限速）：", _speedLimit);

        // 高级组
        var advGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
        };
        advGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        advGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(advGrid, "排除规则（每行一个）：", ExcludeCell());
        AddRow(advGrid, "", _verifyAfterCopy);
        AddRow(advGrid, "", _enableHistory);
        AddRow(advGrid, "历史保留份数/天：", VersionsDaysRow());

        var advanced = new GroupBox { Text = "高级选项", Dock = DockStyle.Fill, AutoSize = true };
        advanced.Controls.Add(advGrid);

        // 底部按钮
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(12),
            WrapContents = false,
        };
        buttons.Controls.AddRange([_btnCancel, _btnOk, _btnTest]);

        Controls.Add(grid);
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(buttons);
        Controls.SetChildIndex(grid, 0);

        // 布局结构：主 grid 占 Fill，按钮条 Dock Bottom —— grid 内嵌 advanced
        grid.Controls.Add(advanced, 0, grid.RowCount);   // 高级组横跨两列
        grid.SetColumnSpan(advanced, 2);

        _btnOk.Click += (_, _) => OnOk();
        _btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _btnTest.Click += (_, _) => TestConnection();
        AcceptButton = _btnOk;
        CancelButton = _btnCancel;
    }

    private static void AddRow(TableLayoutPanel grid, string label, Control input)
    {
        var row = grid.RowCount;
        grid.RowCount = row + 1;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var labelControl = new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left | AnchorStyles.Top,
            Margin = new Padding(3, 6, 12, 3),
        };
        grid.Controls.Add(labelControl, 0, row);
        input.Margin = new Padding(3, 4, 3, 4);
        grid.Controls.Add(input, 1, row);
    }

    private Control PathRow(TextBox box, bool browseLocal)
    {
        var btn = new Button { Text = "浏览…", AutoSize = true };
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Height = box.Height,
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        box.Dock = DockStyle.Fill;
        panel.Controls.Add(box, 0, 0);
        panel.Controls.Add(btn, 1, 0);
        btn.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog();
            if (Directory.Exists(box.Text)) dialog.SelectedPath = box.Text;
            if (dialog.ShowDialog(this) == DialogResult.OK)
                box.Text = dialog.SelectedPath;
        };
        return panel;
    }

    /// <summary>排除规则单元格：规则框 + 快捷按钮行（勾选式选择器 / 常用模板）。</summary>
    private Control ExcludeCell()
    {
        var btnPick = new Button { Text = "勾选要同步的内容…", AutoSize = true };
        var btnTemplates = new Button { Text = "常用模板 ▾", AutoSize = true };
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 0),
        };
        row.Controls.AddRange([btnPick, btnTemplates]);

        var cell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
        };
        cell.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));   // 规则框（v1.7.4：88→64，小屏高度预算）
        cell.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 按钮行
        _exclude.Dock = DockStyle.Fill;
        cell.Controls.Add(_exclude, 0, 0);
        cell.Controls.Add(row, 0, 1);

        btnPick.Click += (_, _) => PickSyncContent();
        btnTemplates.Click += (_, _) => TemplateMenu().Show(btnTemplates, new Point(0, btnTemplates.Height));
        return cell;
    }

    /// <summary>打开勾选器并把未勾选条目翻译成排除规则追加（去重）。路径未填时先拦截引导。</summary>
    private void PickSyncContent()
    {
        if (string.IsNullOrWhiteSpace(_localPath.Text) || string.IsNullOrWhiteSpace(_remotePath.Text))
        {
            MessageBox.Show(this, "请先填写「本地路径」与「远程路径」，再勾选要同步的内容。",
                "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dialog = new FolderPickDialog(
            localPathGet: () => _localPath.Text,
            remotePathGet: () => _remotePath.Text);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        ApplyGeneratedRules(dialog.GeneratedRules, "勾选结果已写入排除规则");
    }

    /// <summary>常用模板菜单。</summary>
    private ContextMenuStrip TemplateMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(MakeTemplateItem("临时与备份文件", ["*.tmp", "*.bak", "~$*"]));
        menu.Items.Add(MakeTemplateItem("系统缩略图", ["Thumbs.db", "desktop.ini"]));
        var yearItem = new ToolStripMenuItem("只同步最近 N 年…");
        yearItem.Click += (_, _) => PickYearRange();
        menu.Items.Add(yearItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(MakeTemplateItem("本引擎临时文件（默认已含）", ["*.datasync-tmp", "*.conflict-*"]));
        return menu;
    }

    private ToolStripMenuItem MakeTemplateItem(string title, string[] rules)
    {
        var item = new ToolStripMenuItem(title);
        item.Click += (_, _) => ApplyGeneratedRules(rules, $"已追加模板：{title}");
        return item;
    }

    /// <summary>「只同步最近 N 年」：打开生成器并把规则去重追加。</summary>
    private void PickYearRange()
    {
        using var dialog = new YearRangeDialog();
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        ApplyGeneratedRules(dialog.GeneratedRules, "年份范围规则已写入排除规则");
    }

    /// <summary>把生成的规则去重追加进排除框并提示。</summary>
    private void ApplyGeneratedRules(string[] additions, string successHint)
    {
        if (additions.Length == 0) return;
        var existing = _exclude.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();
        var merged = ExclusionSuggestions.AppendUnique(existing, additions);
        var added = merged.Length - existing.Count;
        _exclude.Text = string.Join(Environment.NewLine, merged);
        MessageBox.Show(this, added > 0 ? $"{successHint}（新增 {added} 条）" : "规则已存在，未新增。",
            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private Control VersionsDaysRow()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            AutoSize = true,
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var l1 = new Label { Text = "份数", AutoSize = true, Anchor = AnchorStyles.Left };
        var l2 = new Label { Text = "天数", AutoSize = true, Anchor = AnchorStyles.Left };
        panel.Controls.Add(_histVersions, 0, 0);
        panel.Controls.Add(l1, 1, 0);
        panel.Controls.Add(_histDays, 2, 0);
        panel.Controls.Add(l2, 3, 0);
        return panel;
    }

    private void LoadFromConfig()
    {
        _name.Text = Config.Name;
        _mode.SelectedIndex = Config.Mode switch
        {
            SyncMode.Bidirectional => 0,
            SyncMode.ToLocal => 1,
            SyncMode.ToRemote => 2,
            _ => 0,
        };
        _localPath.Text = Config.LocalPath;
        _remotePath.Text = Config.RemotePath;
        _enabled.Checked = Config.Enabled;
        _debounce.Value = Config.DebounceMs;
        _poll.Value = Config.PollIntervalSec;
        _speedLimit.Value = Config.SpeedLimitKBps;
        _verifyAfterCopy.Checked = Config.VerifyAfterCopy;
        _enableHistory.Checked = Config.EnableHistory;
        _histVersions.Value = Config.HistoryMaxVersions;
        _histDays.Value = Config.HistoryRetentionDays;
        _exclude.Text = string.Join(Environment.NewLine, Config.ExcludePatterns);
    }

    private void OnOk()
    {
        if (string.IsNullOrWhiteSpace(_name.Text))
        {
            MessageBox.Show(this, "任务名不能为空。", "校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _name.Focus();
            _name.SelectAll();
            return;
        }
        if (string.IsNullOrWhiteSpace(_localPath.Text))
        {
            MessageBox.Show(this, "本地路径不能为空。", "校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _localPath.Focus();
            return;
        }
        if (string.IsNullOrWhiteSpace(_remotePath.Text))
        {
            MessageBox.Show(this, "远程路径不能为空。", "校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _remotePath.Focus();
            return;
        }

        Config = new SyncTaskConfig(
            _name.Text.Trim(),
            (SyncMode)_mode.SelectedIndex,
            _localPath.Text.Trim(),
            _remotePath.Text.Trim())
        {
            Enabled = _enabled.Checked,
            DebounceMs = (int)_debounce.Value,
            PollIntervalSec = (int)_poll.Value,
            SpeedLimitKBps = (long)_speedLimit.Value,
            VerifyAfterCopy = _verifyAfterCopy.Checked,
            EnableHistory = _enableHistory.Checked,
            HistoryMaxVersions = (int)_histVersions.Value,
            HistoryRetentionDays = (int)_histDays.Value,
            ExcludePatterns = _exclude.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray(),
        };
        DialogResult = DialogResult.OK;
        Close();
    }

    private void TestConnection()
    {
        var localOk = Directory.Exists(_localPath.Text.Trim());
        var remoteOk = Directory.Exists(_remotePath.Text.Trim());
        var message = $"本地路径：{(localOk ? "可达" : "不可达")}{Environment.NewLine}" +
                      $"远程路径：{(remoteOk ? "可达" : "不可达")}";
        MessageBox.Show(this, message, "连通性测试",
            MessageBoxButtons.OK, localOk && remoteOk ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }
}
