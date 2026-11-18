using DataSys.App.Gate;
using DataSys.App.UI;

namespace DataSys.Tests;

/// <summary>UI 交付红线门禁：布局重叠扫描器 + 全部窗体 layout_overlap_count=0 断言。WinForms 控件须 STA 线程。</summary>
[Collection("ui-serial")]
public class LayoutGateTests
{
    internal static void StaRun(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            throw error;
    }

    [Fact]
    public void 扫描器_重叠控件计数为正_干净布局为零() => StaRun(() =>
    {
        using var bad = new TestHostForm();
        var a = new Button { Text = "A", Location = new Point(10, 10), Size = new Size(80, 30) };
        var b = new Button { Text = "B", Location = new Point(30, 20), Size = new Size(80, 30) };   // 与 A 相交
        var c = new Button { Text = "C", Location = new Point(200, 10), Size = new Size(80, 30) };
        bad.Controls.AddRange([a, b, c]);

        using var good = new TestHostForm();
        good.Controls.AddRange([
            new Button { Text = "A", Location = new Point(10, 10), Size = new Size(80, 30) },
            new Button { Text = "C", Location = new Point(200, 10), Size = new Size(80, 30) },
        ]);

        Assert.Equal(1, LayoutOverlapScanner.CountOverlaps(bad));   // A-B 一对
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(good));
    });

    [Fact]
    public void 扫描器_只判同父容器兄弟_父子包含不算重叠() => StaRun(() =>
    {
        using var form = new TestHostForm();
        var panel = new Panel { Location = new Point(10, 10), Size = new Size(300, 200) };
        var inner = new TextBox { Location = new Point(5, 5), Size = new Size(200, 27) };
        panel.Controls.Add(inner);
        form.Controls.Add(panel);

        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(form));   // 父子嵌套不算
    });

    [Fact]
    public void 扫描器_忽略不可见控件() => StaRun(() =>
    {
        using var form = new TestHostForm();
        var hidden = new Button { Text = "H", Location = new Point(10, 10), Size = new Size(80, 30), Visible = false };
        var real = new Button { Text = "R", Location = new Point(10, 10), Size = new Size(80, 30) };
        form.Controls.AddRange([hidden, real]);

        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(form));   // 隐藏控件不参与
    });

    [Fact]
    public void 交付窗体全部通过重叠门禁() => StaRun(() =>
    {
        using var main = new MainForm();
        using var edit = new TaskEditDialog();
        using var log = new LogForm();
        using var pick = new FolderPickDialog();
        using var year = new YearRangeDialog();
        using var result = new SyncResultForm();

        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(main));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(edit));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(log));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(pick));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(year));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(result));
    });
}

public sealed class TestHostForm : Form
{
    // 不显示，仅作为控件容器参与扫描
}
