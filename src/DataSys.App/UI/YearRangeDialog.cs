using DataSys.Core.Scan;

namespace DataSys.App.UI;

/// <summary>「只同步最近 N 年」生成器：输入 N 与文件夹样式，产出对应的排除规则。</summary>
public sealed class YearRangeDialog : Form
{
    private readonly NumericUpDown _years = new()
    {
        Minimum = 1,
        Maximum = 50,
        Value = 1,
        Dock = DockStyle.Fill,
    };
    private readonly ComboBox _style = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill,
    };
    private readonly Button _btnOk = new() { Text = "生成", AutoSize = true };
    private readonly Button _btnCancel = new() { Text = "取消", AutoSize = true };

    /// <summary>确定后可用：生成的排除规则。</summary>
    public string[] GeneratedRules { get; private set; } = [];

    public YearRangeDialog()
    {
        Text = "只同步最近 N 年";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        MinimumSize = new Size(460, 230);
        ClientSize = new Size(460, 230);
        StartPosition = FormStartPosition.CenterParent;

        _style.Items.AddRange(
        [
            "时间戳文件夹（如 202109110844）",
            "年份文件夹（如 2021）",
        ]);
        _style.SelectedIndex = 0;

        var hint = new Label
        {
            Text = $"将排除 {DateTime.Now.Year} 年之前的所有年份条目（2000 年起）。",
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 28,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(12, 0, 0, 0),
            ForeColor = SystemColors.GrayText,
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoSize = true,
            Padding = new Padding(12),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(grid, "最近年数：", _years);
        AddRow(grid, "文件夹样式：", _style);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(12),
            WrapContents = false,
        };
        buttons.Controls.AddRange([_btnCancel, _btnOk]);

        Controls.Add(grid);
        Controls.Add(buttons);
        Controls.Add(hint);

        _btnOk.Click += (_, _) => OnOk();
        _btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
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
            Margin = new Padding(3, 9, 12, 3),
        };
        grid.Controls.Add(labelControl, 0, row);
        input.Margin = new Padding(3, 6, 3, 6);
        grid.Controls.Add(input, 1, row);
    }

    private void OnOk()
    {
        var keepFromYear = DateTime.Now.Year - (int)_years.Value + 1;
        GeneratedRules = ExclusionSuggestions.YearRangeRules(
            keepFromYear, timestampFolders: _style.SelectedIndex == 0, oldestYear: 2000);
        if (GeneratedRules.Length == 0)
        {
            MessageBox.Show(this, "没有需要排除的年份（保留范围已覆盖全部）。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }
}
