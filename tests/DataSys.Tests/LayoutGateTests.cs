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
        using var main = DesignSize.Form(new MainForm());
        using var edit = DesignSize.Form(new TaskEditDialog());
        using var log = DesignSize.Form(new LogForm());
        using var pick = DesignSize.Form(new FolderPickDialog());
        using var year = new YearRangeDialog();
        using var result = DesignSize.Form(new SyncResultForm());
        using var uiError = DesignSize.Form(new UiError("示例错误", "文件被占用", "关闭程序后重试", "E-0001", "详情"));

        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(main));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(edit));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(log));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(pick));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(year));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(result));
        Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(uiError));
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

    // ---------- 高 DPI（v1.7.3）：本机 100% 缩放，无法真实渲染高 DPI；用框架自己的 Scale()（与
    // PerMonitor 模式下「窗体创建于高 DPI 屏幕」走的是同一段缩放代码）把全部窗体放大 1.5 倍再扫。
    // 说明：本程序未配置 HighDpiMode，实际运行于 SystemAware——真实高 DPI 屏由系统整体位图缩放，
    // 版式由 Windows 保证；本测试锁的是将来切到 PerMonitorV2 时的行为 ----------

    private static T ScaleBy150<T>(T form) where T : Form
    {
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-20000, -20000);
        form.Show();   // 离屏显示一帧：句柄与布局就位
        form.Scale(new SizeF(1.5f, 1.5f));
        form.PerformLayout();
        Application.DoEvents();
        return form;
    }

    [Fact]
    public void 七窗体按百分之一百五十缩放后_无重叠与截断()
    {
        StaRun(() =>
        {
            using var main = ScaleBy150(DesignSize.Form(new MainForm()));
            using var edit = ScaleBy150(DesignSize.Form(new TaskEditDialog()));
            using var log = ScaleBy150(DesignSize.Form(new LogForm()));
            using var pick = ScaleBy150(DesignSize.Form(new FolderPickDialog()));
            using var year = ScaleBy150(DesignSize.Form(new YearRangeDialog()));
        using var result = ScaleBy150(DesignSize.Form(new SyncResultForm()));
        using var history = ScaleBy150(DesignSize.Form(new HistoryForm()));   // v1.9 新增窗体，纳入同一口径
        using var uiError = ScaleBy150(DesignSize.Form(new UiError("示例错误", "文件被占用", "关闭程序后重试", "E-0001", "详情")));

        foreach (Form f in new Form[] { main, edit, log, pick, year, result, history, uiError })
            {
                var overlaps = LayoutOverlapScanner.Scan(f);
                Assert.True(overlaps.Count == 0, $"{f.Text} 在 150% 缩放下出现 {overlaps.Count} 处重叠：{string.Join("; ", overlaps.Select(o => $"{o.Container}: [{o.ControlA}]×[{o.ControlB}]"))}");
                var truncations = LayoutOverlapScanner.ScanTruncations(f);
                Assert.True(truncations.Count == 0, $"{f.Text} 在 150% 缩放下出现 {truncations.Count} 处文字放不下：{string.Join("; ", truncations.Select(t => $"{t.Control}「{t.Text}」需{t.NeededPx} 有{t.HavePx}"))}");
            }

            // 固定高度的详情标签：放大后必须还装得下自己的一行字（150% 模拟曾暴露「字体放大、高度没放大」）
            var lineH = TextRenderer.MeasureText(main.DetailHeaderText, main.DetailHeaderFont, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
            Assert.True(main.DetailHeaderHeight >= lineH, $"详情头部高度 {main.DetailHeaderHeight}px 装不下 150% 字体的一行（需 {lineH}px），文字会被裁掉");
        });
    }

    [Fact]
    public void 任务列表状态列_放大后仍放得下状态文案_否则整列被截断()
    {
        StaRun(() =>
        {
            using var main = ScaleBy150(DesignSize.Form(new MainForm()));
            var list = main.TaskList;
            var needed = TextRenderer.MeasureText("等待文件变化（3 项待重试）", list.Font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            var statusWidth = list.Columns[4].Width;
            Assert.True(statusWidth >= needed - 8, $"150% 下状态列 {statusWidth}px 装不下「等待文件变化（3 项待重试）」（需 {needed}px）");
        });
    }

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
        using var main = DesignSize.Form(new MainForm());
        using var edit = DesignSize.Form(new TaskEditDialog());
        using var log = DesignSize.Form(new LogForm());
        using var pick = DesignSize.Form(new FolderPickDialog());
        using var year = new YearRangeDialog();
        using var result = DesignSize.Form(new SyncResultForm());
        using var uiError = DesignSize.Form(new UiError("示例错误", "文件被占用", "关闭程序后重试", "E-0001", "详情"));

        Assert.Empty(LayoutOverlapScanner.ScanTruncations(main));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(edit));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(log));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(pick));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(year));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(result));
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(uiError));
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

    // ---------- v2.0.0 S5-a：门禁补盲（溢出 / 只读文本框可读性 / 原生横向滚动条） ----------

    [Fact]
    public void 溢出扫描_子控件越出父容器为正_干净布局为零() => StaRun(() =>
    {
        using var bad = new TestHostForm { Size = new Size(300, 200) };
        var panel = new Panel { Location = new Point(10, 10), Size = new Size(200, 100) };
        panel.Controls.Add(new Button { Text = "超宽", Location = new Point(150, 10), Size = new Size(120, 30) });   // 右缘 270 > 210
        bad.Controls.Add(panel);
        Assert.Equal(1, LayoutOverlapScanner.ScanOverflows(bad).Count);

        using var clean = new TestHostForm { Size = new Size(300, 200) };
        var panel2 = new Panel { Location = new Point(10, 10), Size = new Size(200, 100) };
        panel2.Controls.Add(new Button { Location = new Point(20, 10), Size = new Size(120, 30) });
        clean.Controls.Add(panel2);
        Assert.Equal(0, LayoutOverlapScanner.ScanOverflows(clean).Count);
    });

    [Fact]
    public void 溢出扫描_可滚动容器豁免() => StaRun(() =>
    {
        using var form = new TestHostForm { Size = new Size(300, 200) };
        var scroll = new Panel { Location = new Point(10, 10), Size = new Size(200, 100), AutoScroll = true };
        scroll.Controls.Add(new Button { Location = new Point(150, 10), Size = new Size(120, 30) });   // 视口外但可滚动
        form.Controls.Add(scroll);
        Assert.Equal(0, LayoutOverlapScanner.ScanOverflows(form).Count);
    });

    [Fact]
    public void 可读性扫描_多行只读文本框不折行且无横向滚动条_违规_折行后不违规() => StaRun(() =>
    {
        using var form = new TestHostForm { Size = new Size(400, 300) };
        var box = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            WordWrap = false,
            ScrollBars = ScrollBars.Vertical,   // 只纵向：长行右半截永远看不到（v1.9.1 日志窗体的缺陷形态）
            Location = new Point(10, 10),
            Size = new Size(300, 100),
        };
        form.Controls.Add(box);
        Assert.Contains(LayoutOverlapScanner.ScanTruncations(form), t => t.Control == box.Name + " 可读性" || t.Control.Contains("可读性"));

        box.WordWrap = true;                     // 修复形态：折行
        Assert.DoesNotContain(LayoutOverlapScanner.ScanTruncations(form), t => t.Control.Contains("可读性"));
    });

    [Fact]
    public void 横向滚动条检测_列宽超宽时为真_放得下时为假() => StaRun(() =>
    {
        using var form = new TestHostForm { Size = new Size(300, 200) };
        var list = new ListView { View = View.Details, Location = new Point(5, 5), Size = new Size(280, 150) };
        list.Columns.Add("很宽的一列", 400);
        form.Controls.Add(list);
        _ = list.Handle;
        form.Show();
        Application.DoEvents();

        Assert.True(LayoutOverlapScanner.HasHorizontalScrollBar(list), "列宽 400 超出客户宽，应有原生横向滚动条");

        list.Columns[0].Width = 100;
        Application.DoEvents();
        Assert.False(LayoutOverlapScanner.HasHorizontalScrollBar(list), "列宽放得下后横向滚动条应消失");
    });

    // ---------- v2.1 B2：任务编辑对话框页签化 ----------

    [Fact]
    public void 任务编辑对话框_拆基本高级两页签_高度预算内且两页签均过门禁()
    {
        StaRun(() =>
        {
            using var edit = DesignSize.Form(new TaskEditDialog());
            Assert.Equal(2, edit.Tabs.TabCount);
            Assert.Equal("基本", edit.Tabs.TabPages[0].Text);
            Assert.Equal("高级", edit.Tabs.TabPages[1].Text);
            Assert.True(edit.Size.Height <= 688, $"外框高 {edit.Size.Height} 超 1080p@150% 预算 688");
            Assert.True(edit.ClientSize.Height < 500, $"页签化后客户区高 {edit.ClientSize.Height} 应收窄");
            var defaultSize = edit.Size;

            for (var tab = 0; tab < edit.Tabs.TabCount; tab++)
            {
                edit.Tabs.SelectedIndex = tab;
                foreach (var (size, label) in new[] { (defaultSize, "默认"), (edit.MinimumSize, "最小") })
                {
                    edit.Size = size;
                    edit.PerformLayout();
                    Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(edit));
                    Assert.Empty(LayoutOverlapScanner.ScanTruncations(edit));
                    Assert.Equal(0, LayoutOverlapScanner.ScanOverflows(edit).Count);
                }
            }

            using var scaled = ScaleBy150(DesignSize.Form(new TaskEditDialog()));
            scaled.Tabs.SelectedIndex = 1;
            scaled.PerformLayout();
            Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(scaled));
            Assert.Empty(LayoutOverlapScanner.ScanTruncations(scaled));
        });
    }
}

public sealed class TestHostForm : Form
{
    // 不显示，仅作为控件容器参与扫描
}
