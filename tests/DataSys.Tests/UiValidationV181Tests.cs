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
        using var dialog = new TaskEditDialog(Config(debounceMs: 50, histDays: 9999));
        Assert.Equal(100m, dialog.DebounceBox.Value);   // 下限夹取（范围 100~60000）
        Assert.Equal(3650m, dialog.HistDaysBox.Value);  // 上限夹取（范围 1~3650）
    });

    [Fact]
    public void 范围内配置_打开编辑对话框_数值原样保留() => StaRun(() =>
    {
        using var dialog = new TaskEditDialog(Config(debounceMs: 1500, histDays: 60));
        Assert.Equal(1500m, dialog.DebounceBox.Value);
        Assert.Equal(60m, dialog.HistDaysBox.Value);
    });

    // ---------- 任务列表列宽方案 ----------

    [Fact]
    public void 列宽方案_默认与最小窗口宽下_全部六列都落在可用宽内()
    {
        var scrollbar = SystemInformation.VerticalScrollBarWidth;
        foreach (var clientWidth in new[] { 696, 944 })   // 最小 720 与默认 960 窗口下列表的可用宽（实测口径）
        {
            var widths = MainForm.ComputeColumnWidths(clientWidth, Control.DefaultFont);
            Assert.Equal(6, widths.Length);
            var total = widths.Sum();
            Assert.True(total <= clientWidth - scrollbar,
                $"客户宽 {clientWidth} 时列宽合计 {total}px 超出可用宽（旧缺陷：最后一列被窗口右缘切掉）");
            var lastSyncRight = widths.Take(5).Sum() + widths[5];
            Assert.True(lastSyncRight <= clientWidth - scrollbar, "「上次同步」列必须完整可见");
            Assert.True(widths[4] >= 90, "状态列必须保留最小宽度（「N 项待重试」曾在其内被截掉）");
            Assert.True(widths[2] >= 60 && widths[3] >= 60, "路径列至少保留下限（靠悬浮提示与横向滚动兜底）");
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
}
