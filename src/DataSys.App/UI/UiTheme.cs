using System.Drawing;
using System.Windows.Forms;

namespace DataSys.App.UI;

/// <summary>
/// v2.1 B2：扁平化主题层（v2.2.0 起白蓝配色：白底内容面 + 蓝色强调色）。零第三方依赖；色板/字体集中于此。
/// 必须由每个窗体构造函数显式调用 <see cref="Apply"/>——布局门禁与测试直接 new 窗体、
/// 不经全局入口；只在 csproj/Main 设全局字体会让门禁量旧字体、真实程序用新字体（门禁失明）。
/// </summary>
public static class UiTheme
{
    public static readonly Color Accent = Color.FromArgb(0x16, 0x77, 0xFF);        // 强调蓝 #1677FF
    public static readonly Color AccentHover = Color.FromArgb(0x09, 0x58, 0xD9);   // 悬停深蓝 #0958D9
    public static readonly Color WindowBg = Color.FromArgb(0xF7, 0xF7, 0xF7);     // #F7F7F7
    public static readonly Color Surface = Color.White;
    public static readonly Color Separator = Color.FromArgb(0xED, 0xED, 0xED);    // #EDEDED
    public static readonly Color TextPrimary = Color.FromArgb(0x19, 0x19, 0x19);  // #191919
    public static readonly Color TextSecondary = Color.FromArgb(0x88, 0x88, 0x88); // #888888
    public static readonly Color Error = Color.FromArgb(0xFA, 0x51, 0x51);        // #FA5151
    public static readonly Color Warning = Color.FromArgb(0xFA, 0x9D, 0x3B);      // #FA9D3B
    public static readonly Color SelectionBg = Color.FromArgb(0xE6, 0xF4, 0xFF);  // 选中浅蓝底 #E6F4FF
    public static readonly Color ButtonBorder = Color.FromArgb(0xDC, 0xDC, 0xDC); // #DCDCDC
    public static readonly Color ButtonHover = Color.FromArgb(0xF2, 0xF2, 0xF2);  // #F2F2F2

    /// <summary>共享字体单例（不得被任何控件 Dispose）。日志/失败框继续用等宽 Consolas。</summary>
    public static readonly Font UiFont = new("Microsoft YaHei UI", 9F);
    public static readonly Font MonoFont = new("Consolas", 9F);

    public static void Apply(Form form)
    {
        form.Font = UiFont;
        form.BackColor = WindowBg;
        form.ForeColor = TextPrimary;
        ApplyChildren(form);
    }

    private static void ApplyChildren(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            ApplyOne(control);
            ApplyChildren(control);
        }
    }

    private static void ApplyOne(Control control)
    {
        switch (control)
        {
            case Button button:
                StyleButton(button);
                break;
            case CheckBox check:
                check.FlatStyle = FlatStyle.Flat;
                check.BackColor = Color.Transparent;
                check.ForeColor = TextPrimary;
                break;
            case RadioButton radio:
                radio.FlatStyle = FlatStyle.Flat;
                radio.BackColor = Color.Transparent;
                radio.ForeColor = TextPrimary;
                break;
            case RichTextBox rich:
                rich.BorderStyle = BorderStyle.FixedSingle;
                rich.BackColor = Surface;
                rich.ForeColor = TextPrimary;
                break;
            case TextBox text:
                text.BorderStyle = BorderStyle.FixedSingle;
                text.BackColor = Surface;
                text.ForeColor = TextPrimary;
                break;
            case ComboBox combo:
                combo.FlatStyle = FlatStyle.Flat;
                combo.BackColor = Surface;
                combo.ForeColor = TextPrimary;
                break;
            case NumericUpDown numeric:
                numeric.BorderStyle = BorderStyle.FixedSingle;
                numeric.BackColor = Surface;
                numeric.ForeColor = TextPrimary;
                break;
            case DateTimePicker picker:
                picker.ForeColor = TextPrimary;
                picker.BackColor = Surface;
                break;
            case ListBox listBox:   // 含 CheckedListBox
                listBox.BackColor = Surface;
                listBox.ForeColor = TextPrimary;
                listBox.BorderStyle = BorderStyle.FixedSingle;
                break;
            case ListView listView:
                listView.BackColor = Surface;
                listView.ForeColor = TextPrimary;
                listView.BorderStyle = BorderStyle.FixedSingle;
                break;
            case DataGridView grid:
                StyleGrid(grid);
                break;
            case TabPage page:
                page.BackColor = Surface;
                page.ForeColor = TextPrimary;
                break;
            case TabControl tabs:
                tabs.BackColor = Surface;
                break;
            case Label label:
                label.BackColor = Color.Transparent;   // ForeColor 不改：显式次文字/错误色保留，默认继承主文字色
                break;
            case StatusStrip status:
                status.BackColor = Surface;
                status.ForeColor = TextSecondary;
                status.SizingGrip = false;
                foreach (ToolStripItem item in status.Items)
                    item.ForeColor = TextSecondary;
                break;
        }
    }

    internal static void StyleButton(Button button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.UseVisualStyleBackColor = false;
        button.BackColor = Surface;
        button.ForeColor = TextPrimary;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = ButtonBorder;
        button.FlatAppearance.MouseOverBackColor = ButtonHover;
        button.FlatAppearance.MouseDownBackColor = SelectionBg;
    }

    /// <summary>强调色实心主按钮（确定/生成/保存等确认动作）。</summary>
    public static void StylePrimary(Button button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.UseVisualStyleBackColor = false;
        button.BackColor = Accent;
        button.ForeColor = Color.White;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = AccentHover;
        button.FlatAppearance.MouseDownBackColor = AccentHover;
    }

    private static void StyleGrid(DataGridView grid)
    {
        grid.EnableHeadersVisualStyles = false;
        grid.BackgroundColor = Surface;
        grid.GridColor = Separator;
        grid.BorderStyle = BorderStyle.None;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.RowHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Surface;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = TextSecondary;
        grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Surface;
        grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = TextSecondary;
        grid.DefaultCellStyle.BackColor = Surface;
        grid.DefaultCellStyle.ForeColor = TextPrimary;
        grid.DefaultCellStyle.SelectionBackColor = SelectionBg;
        grid.DefaultCellStyle.SelectionForeColor = TextPrimary;
        grid.RowHeadersDefaultCellStyle.BackColor = Surface;
        grid.RowHeadersDefaultCellStyle.ForeColor = TextSecondary;
    }
}
