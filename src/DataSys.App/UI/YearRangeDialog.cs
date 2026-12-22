using DataSys.Core.Scan;

namespace DataSys.App.UI;

/// <summary>
/// 「只同步最近 N 年」生成器：文件夹名格式为可编辑模板（YYYY=年份，?=任意一个字符），
/// 下拉内置常用预设，也可完全自定义；带实时预览。
/// </summary>
public sealed class YearRangeDialog : Form
{
    private const string PresetTimestamp = "YYYY????????";   // 202109110844 这类 12 位时间戳
    private const string PresetYear = "YYYY";                // 2021 这类纯年份

    private readonly NumericUpDown _years = new()
    {
        Minimum = 1,
        Maximum = 50,
        Value = 1,
        Dock = DockStyle.Fill,
    };
    private readonly ComboBox _format = new()
    {
        DropDownStyle = ComboBoxStyle.DropDown,   // 可编辑：预设可直接改
        Dock = DockStyle.Fill,
    };
    private readonly Label _preview = new()
    {
        AutoSize = false,
        Height = 28,
        Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(12, 0, 0, 0),
        ForeColor = UiTheme.TextSecondary,
    };
    private readonly Button _btnOk = new() { Text = "生成", AutoSize = true };
    private readonly Button _btnCancel = new() { Text = "取消", AutoSize = true };
    private Label _hint = new();   // 构造函数内赋值（随年数联动的提示文案）

    /// <summary>提示文案（纯函数，测试锁定）：keepFrom = 今年−N+1，排除 keepFrom−1 及更早（最早 2000 年）。</summary>
    internal static string YearRangeHint(int nowYear, int years)
        => $"将排除 {nowYear - years} 年及更早的年份条目（保留 {nowYear - years + 1} 年至今，最早到 2000 年）。格式中 YYYY=年份，?=任意一个字符。";

    private void UpdateHint()
        => _hint.Text = YearRangeHint(DateTime.Now.Year, (int)_years.Value);

    /// <summary>确定后可用：生成的排除规则。</summary>
    public string[] GeneratedRules { get; private set; } = [];

    public YearRangeDialog()
    {
        Text = "只同步最近 N 年";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        MinimumSize = new Size(460, 300);
        ClientSize = new Size(460, 300);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）

        _format.Items.AddRange(
        [
            PresetTimestamp,
            PresetYear,
        ]);
        _format.Text = PresetTimestamp;
        _format.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        // 提示文案随「最近年数」联动（v1.9）：旧文案写死「将排除 {今年} 年之前」——选 N=3 时
        // 实际排除到 2023 年，提示却让人以为排除 2026 年之前，范围判断直接错误
        _years.ValueChanged += (_, _) => UpdateHint();
        var hint = new Label
        {
            Text = YearRangeHint(DateTime.Now.Year, (int)_years.Value),
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 48,   // 两行：文字在 460px 窗宽下折行，30px 会截掉第二行（截断门禁 v1.7.0 抓出）
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(12, 0, 12, 0),
            ForeColor = UiTheme.TextSecondary,
        };
        _hint = hint;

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
        AddRow(grid, "文件夹名格式：", _format);
        grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(_preview, 0, grid.RowCount - 1);
        grid.SetColumnSpan(_preview, 2);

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
        UiTheme.Apply(this);
        UiTheme.StylePrimary(_btnOk);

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

    private void UpdatePreview()
    {
        var template = _format.Text.Trim();
        _preview.Text = template.Contains("YYYY")
            ? $"预览：{template.Replace("YYYY", DateTime.Now.Year.ToString())}"
            : "预览：格式中需包含 YYYY（4 位年份）";
    }

    private void OnOk()
    {
        string template;
        try
        {
            template = _format.Text.Trim();
            var keepFromYear = DateTime.Now.Year - (int)_years.Value + 1;
            GeneratedRules = ExclusionSuggestions.TemplateYearRules(
                template, keepFromYear, oldestYear: 2000);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }
}
