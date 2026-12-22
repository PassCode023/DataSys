using DataSys.Core.Scan;

namespace DataSys.App.UI;

/// <summary>
/// 勾选式目录选择器：列出同步根目录第一层的子目录与文件（复选清单），
/// 默认全选；取消勾选 = 生成对应排除规则。默认扫本地路径，可切换远程。
/// </summary>
public sealed class FolderPickDialog : Form
{
    private readonly Func<string> _localPathGet;
    private readonly Func<string> _remotePathGet;

    private readonly ComboBox _side = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        AutoSize = true,
    };
    private readonly Label _pathLabel = new()
    {
        AutoSize = false,
        AutoEllipsis = true,
        Height = 24,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = UiTheme.TextSecondary,
    };
    private readonly CheckedListBox _list = new()
    {
        Dock = DockStyle.Fill,
        CheckOnClick = true,
        IntegralHeight = false,
    };
    private readonly Button _btnAll = new() { Text = "全选", AutoSize = true };
    private readonly Button _btnNone = new() { Text = "全不选", AutoSize = true };
    private readonly Button _btnRefresh = new() { Text = "刷新", AutoSize = true };
    private readonly Button _btnOk = new() { Text = "确定", AutoSize = true };
    private readonly Button _btnCancel = new() { Text = "取消", AutoSize = true };

    private List<PickEntry> _entries = [];

    /// <summary>确定后可用：未勾选条目翻译出的排除规则（可能为空数组）。</summary>
    public string[] GeneratedRules { get; private set; } = [];

    public FolderPickDialog(Func<string>? localPathGet = null, Func<string>? remotePathGet = null)
    {
        _localPathGet = localPathGet ?? (() => "");
        _remotePathGet = remotePathGet ?? (() => "");

        Text = "勾选要同步的内容";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        MinimumSize = new Size(560, 560);
        ClientSize = new Size(560, 560);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）

        _side.Items.AddRange(["本地路径", "远程路径"]);
        _side.SelectedIndex = 0;
        _side.SelectedIndexChanged += (_, _) => Reload();

        var topBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = false,
            Padding = new Padding(10, 10, 10, 4),
        };
        topBar.Controls.AddRange([new Label { Text = "扫描：", AutoSize = true, Margin = new Padding(3, 6, 6, 3) }, _side, _btnRefresh]);

        var hint = new Label
        {
            Text = "去掉勾选 = 不同步该条目（将自动生成排除规则）",
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 26,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(10, 0, 0, 0),
            ForeColor = UiTheme.TextSecondary,
        };

        var bottomBar = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2 };
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var left = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Padding = new Padding(10) };
        left.Controls.AddRange([_btnAll, _btnNone]);
        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            WrapContents = false,
            Padding = new Padding(10),
        };
        right.Controls.AddRange([_btnCancel, _btnOk]);
        bottomBar.Controls.Add(left, 0, 0);
        bottomBar.Controls.Add(right, 1, 0);

        Controls.Add(_list);
        Controls.Add(hint);
        Controls.Add(_pathLabel);
        Controls.Add(topBar);
        Controls.Add(bottomBar);
        Controls.SetChildIndex(_list, 0);
        UiTheme.Apply(this);
        UiTheme.StylePrimary(_btnOk);

        _btnAll.Click += (_, _) => SetAll(checkedState: true);
        _btnNone.Click += (_, _) => SetAll(checkedState: false);
        _btnRefresh.Click += (_, _) => Reload();
        _btnOk.Click += (_, _) => OnOk();
        _btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        AcceptButton = _btnOk;
        CancelButton = _btnCancel;

        Reload();
    }

    private string CurrentPath => _side.SelectedIndex == 1 ? _remotePathGet() : _localPathGet();

    private void Reload()
    {
        _entries.Clear();
        _list.Items.Clear();
        var root = CurrentPath?.Trim() ?? "";
        _pathLabel.Text = $"目录：{root}";
        if (root.Length == 0 || !Directory.Exists(root))
        {
            _pathLabel.Text += "（不存在或不可达）";
            return;
        }

        try
        {
            var all = Directory.GetFileSystemEntries(root)
                .Select(full => (Name: Path.GetFileName(full), IsDir: Directory.Exists(full)))
                .OrderBy(e => e.IsDir ? 0 : 1)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var (name, isDir) in all)
            {
                _entries.Add(new PickEntry(name, isDir, Checked: true));
                _list.Items.Add($"{name}{(isDir ? "  [目录]" : "")}", isChecked: true);
            }
        }
        catch (Exception ex)
        {
            _pathLabel.Text = FailureText.Notice("读取失败", ex);
        }
    }

    /// <summary>路径提示标签文本（测试断言读取失败时的提示）。</summary>
    internal string PathLabelText => _pathLabel.Text;

    private void SetAll(bool checkedState)
    {
        for (var i = 0; i < _list.Items.Count; i++)
            _list.SetItemChecked(i, checkedState);
    }

    private void OnOk()
    {
        var picks = new List<PickEntry>();
        for (var i = 0; i < _entries.Count && i < _list.Items.Count; i++)
            picks.Add(_entries[i] with { Checked = _list.GetItemChecked(i) });
        GeneratedRules = ExclusionSuggestions.RulesForUnchecked(picks);
        DialogResult = DialogResult.OK;
        Close();
    }
}
