using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>
/// 定时刷新整表重建任务列表，复选框勾选/行选中状态必须跨刷新保留
/// （勾选=详情面板跟随该任务，被抹掉则实时进度面板失效——实测 v1.2.0 反馈缺陷）。
/// </summary>
public class MainFormRefreshTests
{
    private static SyncTaskConfig Config(string name)
        => new(name, SyncMode.Bidirectional, @"D:\DataSysDemo\Local", @"E:\DataSysDemo\Remote");

    [Fact]
    public void 刷新重建后_勾选与选中状态保留()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var main = new MainForm();
            var configs = new List<SyncTaskConfig> { Config("任务A"), Config("任务B") };

            main.RefreshRows(configs);
            var list = main.TaskList;
            Assert.Equal(2, list.Items.Count);
            _ = list.Handle;   // 离屏窗体不创建句柄，而 ListViewItem.Selected 在句柄未建时无效；生产中窗体已显示必有句柄

            list.Items[0].Checked = true;
            list.Items[1].Selected = true;

            main.RefreshRows(configs);   // 模拟每秒定时刷新（整表重建）

            Assert.True(list.Items[0].Checked, "勾选状态被定时刷新抹掉");
            Assert.True(list.Items[1].Selected, "选中状态被定时刷新抹掉");
            Assert.Single(list.CheckedItems);
        });
    }

    [Fact]
    public void 刷新后_任务消失勾选随之清除_新任务不误继承勾选()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var main = new MainForm();
            main.RefreshRows([Config("任务A"), Config("任务B")]);
            _ = main.TaskList.Handle;
            main.TaskList.Items[1].Checked = true;

            main.RefreshRows([Config("任务A"), Config("任务C")]);   // B 被删、C 新增

            Assert.False(main.TaskList.Items[0].Checked, "A 本未勾选，不受影响");
            Assert.False(main.TaskList.Items[1].Checked, "C 不应误继承 B 的勾选");
            Assert.Empty(main.TaskList.CheckedItems);   // B 的勾选随任务消失而清除
        });
    }
}
