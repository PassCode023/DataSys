using DataSys.App;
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

    // ---------- 文字截断门禁（v1.7.0 P2⑬：状态列「N 项待重试」截断从门禁眼皮下漏掉的教训） ----------

    [Fact]
    public void 截断扫描_固定标签文字放不下必须报出() => StaRun(() =>
    {
        using var form = new TestHostForm();
        var bad = new Label
        {
            Text = "等待文件变化（3 项待重试）",
            AutoSize = false,
            Location = new Point(10, 10),
            Size = new Size(90, 22),   // 远小于实际渲染宽度
        };
        var good = new Label
        {
            Text = "等待文件变化（3 项待重试）",
            AutoSize = false,
            Location = new Point(10, 40),
            Size = new Size(300, 22),
        };
        form.Controls.AddRange([bad, good]);

        var found = LayoutOverlapScanner.ScanTruncations(form);
        Assert.Contains(found, t => t.Control == "等待文件变化（3 项待重试）");
        Assert.Single(found);   // 放得下的不报
    });

    [Fact]
    public void 截断扫描_面板里的标签同样要查() => StaRun(() =>
    {
        // v1.7.2：旧实现遇到自身没有文字的容器（Panel/TableLayoutPanel）直接跳过、不再往下查——
        // 详情面板、工具条、结果明细窗里的控件从来没被截断门禁检查过
        using var form = new TestHostForm();
        var panel = new Panel { Location = new Point(10, 10), Size = new Size(300, 100) };
        panel.Controls.Add(new Label
        {
            Text = "等待文件变化（3 项待重试）",
            AutoSize = false,
            Location = new Point(5, 5),
            Size = new Size(90, 22),
        });
        form.Controls.Add(panel);

        var t = Assert.Single(LayoutOverlapScanner.ScanTruncations(form));
        Assert.Equal("等待文件变化（3 项待重试）", t.Text);
    });

    [Fact]
    public void 截断扫描_AutoSize与省略号标签_按钮文字不报() => StaRun(() =>
    {
        using var form = new TestHostForm();
        var auto = new Label
        {
            Text = "很长的标签文字 AutoSize 会按内容伸展所以永远不截断",
            AutoSize = true,
            Location = new Point(10, 10),
        };
        var ellipsis = new Label
        {
            Text = "很长的省略号标签文字会被截短但有明确的视觉信号",
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(10, 40),
            Size = new Size(90, 22),
        };
        var button = new Button { Text = "确定", Location = new Point(10, 70), Size = new Size(80, 30) };
        form.Controls.AddRange([auto, ellipsis, button]);

        Assert.Empty(LayoutOverlapScanner.ScanTruncations(form));
    });

    [Fact]
    public void 门禁模式_运行前数据根强制指向临时目录_不碰真实配置()
    {
        var before = Environment.GetEnvironmentVariable("DATASYS_HOME");
        try
        {
            Environment.SetEnvironmentVariable("DATASYS_HOME", null);   // 模拟不带沙盒变量启动门禁进程

            Program.UseThrowawayDataRoot();

            var home = Environment.GetEnvironmentVariable("DATASYS_HOME");
            Assert.False(string.IsNullOrEmpty(home));
            Assert.StartsWith(Path.GetTempPath(), home!);

            // 再证明这个数据根「不迁移、不建便携目录」：把它喂给裁决逻辑，旁边放一份带配置的 legacy
            var baseDir = Path.Combine(Path.GetTempPath(), $"datasync-gate-{Guid.NewGuid():N}");
            var legacy = Path.Combine(baseDir, "legacy");
            Directory.CreateDirectory(legacy);
            File.WriteAllText(Path.Combine(legacy, "tasks.json"), "{ \"Tasks\": [ { \"Name\": \"x\" } ] }");
            try
            {
                var root = AppPaths.ResolveRoot(envHome: home, baseDirectory: baseDir, legacyRoot: legacy, baseDirectoryWritable: true);

                Assert.Equal(home, root);
                Assert.False(Directory.Exists(Path.Combine(baseDir, "DataSys")));
                Assert.True(File.Exists(Path.Combine(legacy, "tasks.json")));
            }
            finally { try { Directory.Delete(baseDir, true); } catch { } }
        }
        finally { Environment.SetEnvironmentVariable("DATASYS_HOME", before); }
    }

    [Fact]
    public void 版本号来自程序自身的程序集_而不是启动它的宿主()
        => Assert.Equal(typeof(AppInfo).Assembly.GetName().Version!.ToString(3), AppInfo.DisplayVersion);

    [Fact]
    public void 交付窗体全部通过截断门禁() => StaRun(() =>
    {
        using var main = new MainForm();
        using var edit = new TaskEditDialog();
        using var log = new LogForm();
        using var pick = new FolderPickDialog();
        using var year = new YearRangeDialog();
        using var result = new SyncResultForm();

        Assert.Empty(LayoutOverlapScanner.ScanTruncations(main));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(edit));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(log));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(pick));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(year));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(result));
    });

    // ---------- 网格单元格截断（v1.7.2：冲突表「被替换的旧版」列被省略号截掉，门禁只查标签/按钮所以没查到） ----------

    private const string LongCellText = "远程的旧版已另存为 季度报告（最终版）.conflict-20261124-092725.docx";

    private static DataGridView NewGrid(params (string Name, bool Wrap)[] columns)
    {
        var grid = new DataGridView
        {
            Location = new Point(10, 10),
            Size = new Size(300, 120),
            RowHeadersVisible = false,
            AllowUserToAddRows = false,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,   // 换行的行按内容自适应高度
        };
        foreach (var (name, wrap) in columns)
        {
            grid.Columns.Add(name, name);
            grid.Columns[^1].Width = 90;
            grid.Columns[^1].DefaultCellStyle.WrapMode = wrap ? DataGridViewTriState.True : DataGridViewTriState.False;
        }
        grid.Rows.Add(columns.Select(_ => (object)LongCellText).ToArray());
        return grid;
    }

    [Fact]
    public void 截断扫描_网格单元格_不换行的长文本必须报出() => StaRun(() =>
    {
        using var form = new TestHostForm();
        form.Controls.Add(NewGrid(("不换行列", false)));

        var found = LayoutOverlapScanner.ScanTruncations(form);

        var t = Assert.Single(found);
        Assert.Equal("不换行列", t.Control);
        Assert.True(t.NeededPx > t.HavePx);
    });

    [Fact]
    public void 截断扫描_网格单元格_换行的不报_同表不换行的照报() => StaRun(() =>
    {
        using var form = new TestHostForm();
        form.Controls.Add(NewGrid(("换行列", true), ("不换行列", false)));

        var t = Assert.Single(LayoutOverlapScanner.ScanTruncations(form));
        Assert.Equal("不换行列", t.Control);
    });

    [Fact]
    public void 截断扫描_网格单元格_换行但行高不够_文字被压住必须报出() => StaRun(() =>
    {
        using var form = new TestHostForm();
        var grid = NewGrid(("换行列", true));
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;   // 行高不再跟随内容
        grid.Rows[0].Height = 22;
        form.Controls.Add(grid);

        var t = Assert.Single(LayoutOverlapScanner.ScanTruncations(form));
        Assert.Equal("换行列", t.Control);
        Assert.True(t.NeededPx > t.HavePx);
    });
}

public sealed class TestHostForm : Form
{
    // 不显示，仅作为控件容器参与扫描
}
