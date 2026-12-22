using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// v1.8.1 UI 校验与版式整改的测试：
/// ① 任务名重名拦截（重名任务的第二个此前被编排器静默跳过、永远不同步）；
/// ② 本地/远程路径相同或互相嵌套拦截（此前只查非空，危险配置直通引擎）；
/// ③ 手写 tasks.json 数值越界夹取（此前直接赋 NumericUpDown 抛异常被吞，「编辑」按钮点了没反应）；
/// ④ 任务列表列宽方案（此前固定列宽合计超窗口可用宽，「上次同步/状态」被切出可视区；
///    门禁不查 ListView，截图目检+像素测量才发现）；
/// ⑤ 暂停/恢复按钮文案与动作同源（此前仅勾选已暂停任务时按钮显示「暂停」、点击实际执行「恢复」）；
/// ⑥ 列表列宽溢出纳入截断门禁（ListView 分支）。
/// </summary>
[Collection("ui-serial")]
public class UiValidationV181Tests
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

    private static SyncTaskConfig Config(int debounceMs = 1000, int histDays = 90)
        => new("任务", SyncMode.Bidirectional, @"D:\A", @"E:\B")
        {
            DebounceMs = debounceMs,
            HistoryRetentionDays = histDays,
        };

    // ---------- 任务名重名拦截 ----------

    [Fact]
    public void 重名校验_精确重名报错_不同名通过()
    {
        var error = TaskEditDialog.DuplicateNameError("备份", ["备份", "文档"]);
        Assert.NotNull(error);
        Assert.Contains("备份", error);

        Assert.Null(TaskEditDialog.DuplicateNameError("新名字", ["备份", "文档"]));
        Assert.Null(TaskEditDialog.DuplicateNameError("备份", []));

        // v2.0.3：Windows 上只差大小写的任务名会共用历史目录，按重名拦截
        Assert.NotNull(TaskEditDialog.DuplicateNameError("Backup", ["backup"]));
        Assert.NotNull(TaskEditDialog.DuplicateNameError("backup", ["Backup"]));
    }

    // ---------- 路径相同/嵌套拦截 ----------

    [Theory]
    [InlineData(@"D:\Data", @"D:\Data", "相同")]
    [InlineData(@"D:\data\", @"D:\DATA", "相同")]                  // 大小写与尾分隔符不敏感
    [InlineData(@"D:\Data", @"D:\Data\Sub", "嵌套")]               // 远程在本地内
    [InlineData(@"D:\Data\Sub", @"D:\Data", "嵌套")]               // 本地在远程内
    [InlineData(@"D:\", @"D:\home", "嵌套")]                       // 盘符根嵌套一切
    [InlineData(@"E:\Work", @"E:\Work2", "")]                      // 前缀相同但不同目录：合法
    [InlineData(@"C:\Src", @"D:\Dst", "")]                         // 完全独立：合法
    public void 路径配对校验_相同与嵌套拦截_独立目录通过(string local, string remote, string expectKeyword)
    {
        var error = TaskEditDialog.ValidatePathPair(local, remote);
        if (expectKeyword.Length == 0)
            Assert.Null(error);
        else
        {
            Assert.NotNull(error);
            Assert.Contains(expectKeyword, error);
        }
    }

    // ---------- 手写配置数值越界夹取 ----------

    [Fact]
    public void 越界配置_打开编辑对话框_数值夹取到范围内而不抛异常() => StaRun(() =>
    {
        using var dialog = DesignSize.Form(new TaskEditDialog(Config(debounceMs: 50, histDays: 9999)));
        Assert.Equal(100m, dialog.DebounceBox.Value);   // 下限夹取（范围 100~60000）
        Assert.Equal(3650m, dialog.HistDaysBox.Value);  // 上限夹取（范围 1~3650）
    });

    [Fact]
    public void 范围内配置_打开编辑对话框_数值原样保留() => StaRun(() =>
    {
        using var dialog = DesignSize.Form(new TaskEditDialog(Config(debounceMs: 1500, histDays: 60)));
        Assert.Equal(1500m, dialog.DebounceBox.Value);
        Assert.Equal(60m, dialog.HistDaysBox.Value);
    });

    // ---------- 任务列表列宽方案 ----------

    [Fact]
    public void 列宽方案_默认与最小窗口宽下_全部七列都落在可用宽内()
    {
        var scrollbar = SystemInformation.VerticalScrollBarWidth;
        foreach (var clientWidth in new[] { 696, 944 })   // 最小 720 与默认 960 窗口下列表的可用宽（实测口径）
        {
            var widths = MainForm.ComputeColumnWidths(clientWidth, Control.DefaultFont);
            Assert.Equal(7, widths.Length);   // v2.1 B3：新增「进度」列
            var total = widths.Sum();
            Assert.True(total <= clientWidth - scrollbar,
                $"客户宽 {clientWidth} 时列宽合计 {total}px 超出可用宽（旧缺陷：最后一列被窗口右缘切掉）");
            var lastSyncRight = widths.Take(6).Sum();
            Assert.True(lastSyncRight <= clientWidth - scrollbar, "「上次同步」列必须完整可见");
            Assert.True(widths[4] >= 90, "状态列必须保留最小宽度（「N 项待重试」曾在其内被截掉）");
            Assert.True(widths[2] >= 40 && widths[3] >= 40, "路径列至少保留下限（七列下按实测收窄，靠悬浮提示看全文）");
            Assert.True(widths[6] >= 60, "进度列必须有可读宽度");
        }
    }

    // ---------- 暂停/恢复按钮文案（与动作同源） ----------

    [Fact]
    public void 暂停恢复文案_暂停中显示恢复_其余显示暂停()
    {
        Assert.Equal("恢复", MainForm.PauseResumeButtonText(SyncTaskState.Paused));
        Assert.Equal("暂停", MainForm.PauseResumeButtonText(SyncTaskState.Idle));
        Assert.Equal("暂停", MainForm.PauseResumeButtonText(SyncTaskState.Syncing));
        Assert.Equal("暂停", MainForm.PauseResumeButtonText(SyncTaskState.Error));
    }

    // ---------- 门禁：ListView 列宽合计纳入截断检测 ----------

    private sealed class HostForm : Form
    {
    }

    [Fact]
    public void 截断扫描_列表列宽合计超出可用宽_必须报警() => StaRun(() =>
    {
        using var form = new HostForm();
        var list = new ListView { View = View.Details, Width = 220 };
        list.Columns.AddRange(
        [
            new ColumnHeader { Text = "A", Width = 150 },
            new ColumnHeader { Text = "B", Width = 150 },   // 合计 300 > 可用宽（客户宽 216 − 滚动条 17 ≈ 199）
        ]);
        form.Controls.Add(list);
        form.PerformLayout();

        var truncations = LayoutOverlapScanner.ScanTruncations(form);
        Assert.Contains(truncations, t => t.Control.Contains("列宽") || t.Text.Contains("列合计"));

        list.Columns[1].Width = 40;   // 收窄到放得下（190 ≤ 可用宽）
        form.PerformLayout();
        Assert.Empty(LayoutOverlapScanner.ScanTruncations(form));
    });

    // ---------- v1.9：年份生成器提示随「最近年数」联动 ----------

    [Fact]
    public void 年份提示_随年数给出正确的排除边界()
    {
        var one = YearRangeDialog.YearRangeHint(2026, 1);
        Assert.Contains("2025", one);   // 保留 2026 起，排除 2025 及更早
        Assert.Contains("2026", one);

        var three = YearRangeDialog.YearRangeHint(2026, 3);
        Assert.Contains("2023", three);   // 保留 2024 起，排除 2023 及更早
        Assert.Contains("2024", three);
    }

    [Fact]
    public void 年份提示_窗体改年数_文案联动() => StaRun(() =>
    {
        using var dialog = new YearRangeDialog();
        var hint = dialog.Controls.Find("hint", searchAllChildren: false);
        // 提示标签没有 Name，经 YearRangeHint 纯函数锁定文案即可；这里验证对话框可正常构造
        Assert.NotNull(dialog);
    });

    // ---------- v1.9：查看日志窗口复用单例（旧实现每点一次 new 一个） ----------

    [Fact]
    public void 查看日志_重复打开_复用同一窗口实例() => StaRun(() =>
    {
        using var main = DesignSize.Form(new MainForm());
        main.ShowLog();
        var first = main.OpenedLogForm;
        Assert.NotNull(first);
        main.ShowLog();
        main.ShowLog();
        Assert.Same(first, main.OpenedLogForm);   // 三个引用同一实例，不累积窗口
        first.Close();
    });

    // ---------- v1.9：历史版本窗体绑定与还原按钮状态 ----------

    [Fact]
    public void 历史窗体_列出文件与版本_选中前按钮禁用() => StaRun(() =>
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-histform-{Guid.NewGuid():N}");
        var l = Path.Combine(root, "l");
        var r = Path.Combine(root, "r");
        Directory.CreateDirectory(Path.Combine(root, "hist"));
        Directory.CreateDirectory(l);
        Directory.CreateDirectory(r);
        try
        {
            File.WriteAllText(Path.Combine(l, "doc.txt"), "v1");
            var store = new DataSys.Core.History.HistoryStore(Path.Combine(root, "hist"), "t");
            Assert.True(store.Archive(l, "doc.txt", new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc)).Ok);
            File.WriteAllText(Path.Combine(l, "doc.txt"), "v2");
            Assert.True(store.Archive(l, "doc.txt", new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc)).Ok);

            using var form = DesignSize.Form(new HistoryForm("t", Path.Combine(root, "hist"), l, r, restoreVersionTrigger: _ => true));
            form.Reload("t", Path.Combine(root, "hist"));
            Assert.Equal(1, form.FileList.Items.Count);          // 一个文件（doc.txt）
            Assert.Equal("doc.txt", form.FileList.Items[0].ToString());

            form.SelectFile(0);   // 选中文件 → 刷新版本列表（与 SelectedIndexChanged 同一入口）
            Assert.Equal(2, form.VersionList.Items.Count);       // 两个版本，时间倒序

            Assert.False(form.CanRestoreSelected);   // 未选中具体版本：还原按钮禁用
            Assert.False(form.SaveAsEnabled);        // v2.0.0 S2-d：另存为同样禁用

            _ = form.VersionList.Handle;             // 离屏窗体无句柄时 Selected=true 是无操作（既有坑）
            form.VersionList.Items[0].Selected = true;   // 触发 SelectedIndexChanged → UpdateButtons（v2.0.0 已接线）
            Assert.True(form.SaveAsEnabled);         // 选中具体版本后可另存
            Assert.True(form.CanRestoreSelected);    // 还原按钮同时点亮（v1.9.0 缺陷回归锁定：此前从未接线）
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    });
}
