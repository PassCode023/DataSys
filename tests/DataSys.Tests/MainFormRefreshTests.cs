using DataSys.App;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Runtime;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>
/// 定时刷新整表重建任务列表，复选框勾选/行选中状态必须跨刷新保留
/// （勾选=详情面板跟随任务，被抹掉则实时进度面板失效——实测 v1.2.0 反馈缺陷）。
/// </summary>
[Collection("ui-serial")]
public class MainFormRefreshTests
{
    private static SyncTaskConfig Config(string name)
        => new(name, SyncMode.Bidirectional, @"D:\DataSysDemo\Local", @"E:\DataSysDemo\Remote");

    private static void ResetUiState()
    {
        try { File.Delete(Path.Combine(AppPaths.Root, "ui-state.json")); } catch { }
    }

    [Fact]
    public void 状态图标映射_运行绿箭_暂停黄条_停止红圈_异常叹号()
    {
        var enabled = Config("任务A");
        var disabled = new SyncTaskConfig("任务B", SyncMode.Bidirectional, @"D:\A", @"E:\B") { Enabled = false };

        Assert.Equal("run", MainForm.StateIconKey(enabled, SyncTaskState.Idle));
        Assert.Equal("run", MainForm.StateIconKey(enabled, SyncTaskState.Syncing));
        Assert.Equal("paused", MainForm.StateIconKey(enabled, SyncTaskState.Paused));
        Assert.Equal("error", MainForm.StateIconKey(enabled, SyncTaskState.Error));
        Assert.Equal("stopped", MainForm.StateIconKey(disabled, SyncTaskState.Idle));
        Assert.Equal("stopped", MainForm.StateIconKey(disabled, SyncTaskState.Error));
    }

    [Fact]
    public void 行首图标_随任务状态与启用变化()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            var disabled = new SyncTaskConfig("任务B", SyncMode.Bidirectional, @"D:\A", @"E:\B") { Enabled = false };
            main.RefreshRows([Config("任务A"), disabled]);

            Assert.Equal("run", main.TaskList.Items[0].ImageKey);      // 启用任务=绿色箭头
            Assert.Equal("stopped", main.TaskList.Items[1].ImageKey);  // 禁用任务=红色圆圈

            // 自截图留档：真实图标渲染（交付前人工复核，不依赖桌面解锁状态）
            main.CaptureScreenshot(@"D:\CodingProject\DataSys\verify\screenshots\v139-state-icons.png");
        });
    }

    [Fact]
    public void 刷新重建后_勾选与选中状态保留()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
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
            ResetUiState();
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

    [Fact]
    public void 勾选状态跨实例记忆_重启后详情面板直接在()
    {
        // 生产语义：tasks.json 先于窗口存在。实例 A 勾选任务 → （模拟重启）实例 B 首个刷新即恢复勾选
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            var configs = new List<SyncTaskConfig> { Config("任务A"), Config("任务B") };
            TaskConfigStore.Save(AppPaths.ConfigPath, configs);   // 生产中配置文件总是先在

            using (var first = new MainForm())
            {
                first.RefreshRows(configs);
                _ = first.TaskList.Handle;                // 离屏无句柄时 ItemChecked 不触发，须先建句柄（生产窗体恒有）
                first.TaskList.Items[1].Checked = true;   // ItemChecked → 写 ui-state
            }

            using (var second = new MainForm())   // 模拟重启后的新窗口
            {
                second.RefreshRows(configs);
                Assert.True(second.TaskList.Items[1].Checked, "重启后勾选应从 ui-state 恢复");
                Assert.False(second.TaskList.Items[0].Checked);
            }
        });
    }

    // ---------- v1.5.0 P0-4：按钮跟随点选行、勾选仅驱动详情面板 ----------

    [Fact]
    public void 按钮操作目标优先点选行_勾选不得抢占()
    {
        // 旧实现勾选优先于点选：勾了任务A后点选高亮任务B再点「删除」，删的是A——误删陷阱
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            main.RefreshRows([Config("任务A"), Config("任务B")]);
            var list = main.TaskList;
            _ = list.Handle;
            list.Items[0].Checked = true;    // 勾选 A（详情面板跟随它）
            list.Items[1].Selected = true;   // 点选 B（高亮行）

            Assert.Equal("任务B", main.SelectedTaskName());
        });
    }

    [Fact]
    public void 无点选时按钮目标回退到勾选任务()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            main.RefreshRows([Config("任务A"), Config("任务B")]);
            _ = main.TaskList.Handle;
            main.TaskList.Items[1].Checked = true;   // 只勾选，未点选

            Assert.Equal("任务B", main.SelectedTaskName());
        });
    }

    [Fact]
    public void 详情面板跟随勾选任务_头部标注任务名()
    {
        // 勾选多项时详情只跟随列表第一个勾选项——头部必须写明跟随的是谁，不能让用户猜
        var local = Path.Combine(Path.GetTempPath(), $"datasync-ui-{Guid.NewGuid():N}-l");
        var remote = Path.Combine(Path.GetTempPath(), $"datasync-ui-{Guid.NewGuid():N}-r");
        var stateDir = Path.Combine(Path.GetTempPath(), $"datasync-ui-{Guid.NewGuid():N}-state");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(stateDir);
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                ResetUiState();
                var configs = new List<SyncTaskConfig>
                {
                    new("任务A", SyncMode.Bidirectional, local, remote),
                    new("任务B", SyncMode.Bidirectional, local, remote),
                };
                var configPath = Path.Combine(stateDir, "tasks.json");
                TaskConfigStore.Save(configPath, configs);
                using var orch = new SyncOrchestrator(configPath, Path.Combine(stateDir, "db"));
                orch.StartAll();
                try
                {
                    using var main = new MainForm(orch);
                    main.RefreshRows(configs);
                    _ = main.TaskList.Handle;
                    main.TaskList.Items[0].Checked = true;   // ItemChecked → 详情面板跟随
                    main.UpdateDetails();

                    Assert.StartsWith("「任务A」", main.DetailHeaderText);
                    Assert.Contains("「任务A」", main.DetailHeaderText);
                }
                finally { orch.Dispose(); }
            });
        }
        finally
        {
            try { Directory.Delete(local, true); } catch { }
            try { Directory.Delete(remote, true); } catch { }
            try { Directory.Delete(stateDir, true); } catch { }
        }
    }
}
