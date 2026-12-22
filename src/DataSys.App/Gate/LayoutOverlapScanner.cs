using System.Reflection;
using System.Text;

namespace DataSys.App.Gate;

/// <summary>
/// UI 交付红线门禁：同父容器内任意两个可见控件矩形不得相交。
/// 逐窗体递归扫描，返回重叠对计数与明细（供 verify.cmd 断言 layout_overlap_count=0）。
/// 可见性判定用控件自身的 Visible 设计态标志（反射 Control.GetState），
/// 因为 Control.Visible 在窗体未显示时恒为 false，会漏判离屏渲染的窗体。
/// </summary>
public static class LayoutOverlapScanner
{
    public sealed record Overlap(string Container, string ControlA, string ControlB,
        Rectangle Intersection);

    /// <summary>一处文字截断：控件名、文本、实际渲染宽度、可用宽度。</summary>
    public sealed record Truncation(string Container, string Control, string Text,
        int NeededPx, int HavePx);

    /// <summary>一处子控件越出父容器客户区（v2.0.0 S5-a）。</summary>
    public sealed record ControlOverflow(string Container, string Control,
        Rectangle ChildBounds, Rectangle ParentBounds);

    private const int ControlStateVisible = 0x2;   // Control.ControlStates.Visible（.NET 10 下 States 枚举同名成员）
    private static readonly MethodInfo? GetState = typeof(Control).GetMethods(
        BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault(m => m.Name == "GetState");
    private static readonly object? VisibleFlag = MakeFlag();

    private static object? MakeFlag()
    {
        var param = GetState?.GetParameters()[0].ParameterType;
        return param is null ? null : (param.IsEnum ? Enum.ToObject(param, ControlStateVisible) : (object)ControlStateVisible);
    }

    public static int CountOverlaps(Control root) => Scan(root).Count;

    /// <summary>
    /// 文字截断扫描（v1.7.0 P2⑬）：静态文本控件（固定 Label / Button / CheckBox）的文字
    /// 按实际渲染宽度度量，放不下即报——「N 项待重试」在 90px 状态列里被截掉正是从
    /// 只查重叠的门禁眼皮下漏掉的。AutoSize（内容自适应）与 AutoEllipsis（有明确省略号
    /// 视觉信号）不报；多行 TextBox/富文本容器不参与。动态内容（列表单元格）由
    /// StatusCellText 列宽测试另行锁定。
    /// </summary>
    public static IReadOnlyList<Truncation> ScanTruncations(Control root)
    {
        root.PerformLayout();
        var results = new List<Truncation>();
        WalkTruncations(root, results);
        return results;
    }

    private static void WalkTruncations(Control container, List<Truncation> results)
    {
        foreach (var c in container.Controls.Cast<Control>())
        {
            if (!IsEffectivelyVisible(c) || c.Width <= 0)
                continue;

            if (c is DataGridView grid)
                ScanGridCells(container, grid, results);   // 网格自身没有 Text，截断发生在单元格：单独度量
            else if (c is ListView list && list.View == View.Details && list.Columns.Count > 0)
                ScanListColumns(container, list, results); // v1.8.1：列表列宽合计超出可用宽即报
            else if (c is TextBox { Multiline: true, ReadOnly: true } box)
            {
                // v2.0.0 S5-a 可读性：只读多行文本框必须能看全长行——要么折行，要么有横向滚动条。
                // v1.9.1 的日志窗体两样都没有，比窗口宽的日志行右半截永远看不到（目检才发现，门禁此前不查文本框）
                var horizontal = box.ScrollBars is ScrollBars.Both or ScrollBars.Horizontal;
                if (!box.WordWrap && !horizontal)
                    results.Add(new Truncation(GetPath(container), DisplayName(box) + " 可读性",
                        "多行只读文本框既不折行也没有横向滚动条，超出宽度的行永远看不到", 1, 0));
            }
            else if (c is RichTextBox { ReadOnly: true } rich)
            {
                // v2.1 B4：日志窗体正文改 RichTextBox——只读多行可读性规则同样适用
                var horizontal = rich.ScrollBars is RichTextBoxScrollBars.Both or RichTextBoxScrollBars.Horizontal;
                if (!rich.WordWrap && !horizontal)
                    results.Add(new Truncation(GetPath(container), DisplayName(rich) + " 可读性",
                        "多行只读文本框既不折行也没有横向滚动条，超出宽度的行永远看不到", 1, 0));
            }
            else if (!string.IsNullOrWhiteSpace(c.Text))
            {
                // 静态文本控件按各自规则实测：Label 允许折行（按宽度约束量所需高度），
                // Button/CheckBox 单行（按宽度）；多行 TextBox/自适应/省略号控件不参与
                if (c is Label label)
                {
                    if (label.AutoSize || label.AutoEllipsis)
                        continue;
                    var neededHeight = TextRenderer.MeasureText(c.Text, c.Font,
                        new Size(c.ClientSize.Width, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.WordBreak).Height;
                    var haveHeight = c.ClientSize.Height;
                    if (neededHeight > haveHeight + 2)
                        results.Add(new Truncation(GetPath(container), DisplayName(c), c.Text, neededHeight, haveHeight));
                }
                else if (c is ButtonBase button)
                {
                    if (button.AutoSize)
                        continue;
                    var needed = TextRenderer.MeasureText(c.Text, c.Font,
                        new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                    var have = c.ClientSize.Width;
                    if (needed > have)
                        results.Add(new Truncation(GetPath(container), DisplayName(c), c.Text, needed, have));
                }
            }

            // 容器（Panel/TableLayoutPanel 等）自身没有文字，但里面的控件必须查
            WalkTruncations(c, results);
        }
    }

    /// <summary>
    /// 网格单元格（v1.7.2）：冲突表「被替换的旧版」列被省略号截掉，而门禁只查标签/按钮，从眼皮下漏掉。
    /// 按单元格自身的换行设置度量——不换行的长文本会被省略号截掉；开了换行但行高不够，文字会被压住。
    /// </summary>
    private static void ScanGridCells(Control container, DataGridView grid, List<Truncation> results)
    {
        if (!IsEffectivelyVisible(grid) || grid.Width <= 0) return;
        foreach (DataGridViewRow row in grid.Rows)
        {
            if (!row.Visible) continue;
            // 行高自适应在窗体显示后才生效，而门禁扫描发生在显示前：按内容算出该有的行高
            var rowHeight = grid.AutoSizeRowsMode == DataGridViewAutoSizeRowsMode.None
                ? row.Height
                : Math.Max(row.Height, row.GetPreferredHeight(row.Index, DataGridViewAutoSizeRowMode.AllCells, false));
            foreach (DataGridViewCell cell in row.Cells)
            {
                var column = grid.Columns[cell.ColumnIndex];
                if (!column.Visible) continue;
                var text = cell.FormattedValue?.ToString();
                if (string.IsNullOrEmpty(text)) continue;

                var style = cell.InheritedStyle;
                var wrap = style.WrapMode == DataGridViewTriState.True;
                var needed = TextRenderer.MeasureText(text, style.Font ?? grid.Font,
                    new Size(wrap ? Math.Max(1, column.Width - style.Padding.Horizontal) : int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | (wrap ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine));
                var wanted = wrap ? needed.Height : needed.Width;
                var have = wrap ? rowHeight - style.Padding.Vertical : column.Width - style.Padding.Horizontal;
                if (wanted > have + 2)   // 2px 容差：网格自身的度量与此处略有出入，放得下的不报
                    results.Add(new Truncation(GetPath(container), column.HeaderText, text, wanted, have));
            }
        }
    }

    /// <summary>
    /// ListView 列宽合计（v1.8.1）：任务列表六列固定宽度曾合计约 950px、超出窗口可用宽——
    /// 「上次同步」末位在默认尺寸被右缘切掉、「状态」在最小尺寸被切，而 Label/Button 截断
    /// 扫描与重叠扫描都查不到 ListView 列。列宽合计超出「控件可用宽 − 纵向滚动条余量」即报。
    /// </summary>
    private static void ScanListColumns(Control container, ListView list, List<Truncation> results)
    {
        var total = 0;
        foreach (ColumnHeader col in list.Columns)
            total += col.Width;
        var available = list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
        if (total > available)
            results.Add(new Truncation(GetPath(container), DisplayName(list) + " 列宽",
                $"全部 {list.Columns.Count} 列合计 {total}px", total, available));
    }

    public static IReadOnlyList<Overlap> Scan(Control root)
    {
        root.PerformLayout();
        var results = new List<Overlap>();
        Walk(root, results);
        return results;
    }

    /// <summary>
    /// 子控件越出父容器客户区扫描（v2.0.0 S5-a）：v1.9.1 验收的两处缺陷同出一类——自动检测此前
    /// 只判「同层兄弟相交」，看不见「内容比容器宽/高」。子控件边界必须落在父容器客户区内
    /// （2px 容差吸收边框/焦点环）；开启了 AutoScroll 的容器豁免（内容本就该滚动查看）。
    /// </summary>
    public static IReadOnlyList<ControlOverflow> ScanOverflows(Control root)
    {
        root.PerformLayout();
        var issues = new List<ControlOverflow>();
        WalkOverflows(root, issues);
        return issues;
    }

    private static void WalkOverflows(Control parent, List<ControlOverflow> issues)
    {
        if (parent is ScrollableControl { AutoScroll: true }) return;   // 可滚动容器：内容本就该滚动查看
        foreach (var child in parent.Controls.Cast<Control>())
        {
            if (!IsEffectivelyVisible(child) || child.Width <= 0 || child.Height <= 0)
                continue;
            var allowed = parent.ClientRectangle;
            allowed.Inflate(2, 2);
            if (!allowed.Contains(child.Bounds))
                issues.Add(new ControlOverflow(GetPath(parent), DisplayName(child), child.Bounds, parent.ClientRectangle));
            WalkOverflows(child, issues);
        }
    }

    /// <summary>原生横向滚动条检测（v2.0.0 S5-a）：列宽合计放得下时不应有横向滚动条——
    /// v1.9.1 的缩放残留滚动条教训。查原生样式位（WS_HSCROLL），不受 WinForms 属性影响。</summary>
    public static bool HasHorizontalScrollBar(Control control)
    {
        const int GWL_STYLE = -16;
        const long WS_HSCROLL = 0x00100000;
        if (!control.IsHandleCreated) return false;
        return (GetWindowLong(control.Handle, GWL_STYLE) & WS_HSCROLL) != 0;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern long GetWindowLong(IntPtr hWnd, int nIndex);

    private static void Walk(Control container, List<Overlap> results)
    {
        var visible = container.Controls.Cast<Control>()
            .Where(c => IsEffectivelyVisible(c) && c.Width > 0 && c.Height > 0)
            .ToList();

        for (var i = 0; i < visible.Count; i++)
        {
            for (var j = i + 1; j < visible.Count; j++)
            {
                var a = visible[i];
                var b = visible[j];
                var intersection = Rectangle.Intersect(a.Bounds, b.Bounds);
                if (intersection.Width > 0 && intersection.Height > 0)
                {
                    results.Add(new Overlap(GetPath(container), DisplayName(a), DisplayName(b), intersection));
                }
            }
        }

        foreach (var child in visible)
            Walk(child, results);
    }

    /// <summary>
    /// 自身 + 全部中间祖先的 Visible 设计态标志。根窗体本身不检查：
    /// .NET 10 中未显示窗体的该状态位为 False（与 .NET Framework 行为不同），而门禁扫描即视为窗体可见。
    /// </summary>
    private static bool IsEffectivelyVisible(Control c)
    {
        var cur = c;
        while (true)
        {
            if (cur.Parent is null)
                return true;   // 到根：根按契约视为可见
            if (!OwnVisibleFlag(cur))
                return false;
            cur = cur.Parent;
        }
    }

    private static bool OwnVisibleFlag(Control c)
    {
        try
        {
            if (GetState is not null && VisibleFlag is not null)
                return (bool)GetState.Invoke(c, [VisibleFlag])!;
        }
        catch
        {
            // 反射不可用时退回实际可见性（仅影响未显示窗体的判定完整性）
        }
        return c.Visible;
    }

    private static string DisplayName(Control c)
        => string.IsNullOrEmpty(c.Name) ? (string.IsNullOrEmpty(c.Text) ? c.GetType().Name : c.Text) : c.Name;

    private static string GetPath(Control c)
    {
        var sb = new StringBuilder();
        for (var cur = c; cur is not null; cur = cur.Parent)
        {
            sb.Insert(0, DisplayName(cur));
            if (cur.Parent is not null)
                sb.Insert(0, " / ");
        }
        return sb.ToString();
    }
}
