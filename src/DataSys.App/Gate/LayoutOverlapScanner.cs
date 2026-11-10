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

    public static IReadOnlyList<Overlap> Scan(Control root)
    {
        root.PerformLayout();
        var results = new List<Overlap>();
        Walk(root, results);
        return results;
    }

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
