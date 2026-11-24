using DataSys.App;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Exec;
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

    /// <summary>轮询等待条件成立，超时返回 false（与 SyncTaskRunnerTests 同口径）。</summary>
    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 15000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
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
            if (TestBootstrap.ScreenshotPath("v139-state-icons.png") is { } shot)
                main.CaptureScreenshot(shot);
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

    // ---------- v1.6.0：失败标记上行到任务列表 ----------

    private static readonly SyncPassSummary SummaryWithFailures =
        new(DateTime.UtcNow, Copied: 0, Deleted: 0, Conflicts: 0, Renamed: 0, Failed: 3, LogEntries: []);

    private static SyncTaskStatus StatusWith(SyncTaskState state, SyncPassSummary? summary, LiveProgress? live)
        => new(state, DateTime.UtcNow, summary, live);

    private static LiveProgress LiveWithFailures(int count)
        => new(SyncProgressPhase.Idle, 0, 0, null, [],
            Enumerable.Range(0, count).Select(i =>
                new FailedAction(new ActionItem(ActionKind.CopyToRemote, $"f{i}.txt", null), "被占用")).ToList());

    [Fact]
    public void 空闲但上轮有失败_状态列追加待重试_行橙色()
    {
        var config = Config("任务A");
        var status = StatusWith(SyncTaskState.Idle, SummaryWithFailures, LiveWithFailures(1));

        Assert.Equal("等待文件变化（3 项待重试）", MainForm.StatusCellText(config, status));
        Assert.Equal(MainForm.RetryOrange, MainForm.RowColor(config, status));   // 一眼可见：绿箭行不再掩盖失败
    }

    [Fact]
    public void 失败计数优先取轮摘要_无摘要时退回实时清单()
    {
        var config = Config("任务A");
        var summaryOnly = StatusWith(SyncTaskState.Idle, SummaryWithFailures, LiveProgress.Empty);
        Assert.Equal("等待文件变化（3 项待重试）", MainForm.StatusCellText(config, summaryOnly));

        var liveOnly = StatusWith(SyncTaskState.Idle, null, LiveWithFailures(2));
        Assert.Equal("等待文件变化（2 项待重试）", MainForm.StatusCellText(config, liveOnly));
    }

    [Fact]
    public void 正常空闲_同步中_错误_禁用_语义均不变()
    {
        var config = Config("任务A");
        Assert.Equal("等待文件变化", MainForm.StatusCellText(config, StatusWith(SyncTaskState.Idle, null, LiveProgress.Empty)));
        Assert.Null(MainForm.RowColor(config, StatusWith(SyncTaskState.Idle, null, LiveProgress.Empty)));

        Assert.Equal("同步中", MainForm.StatusCellText(config, StatusWith(SyncTaskState.Syncing, null, LiveProgress.Empty)));
        Assert.Null(MainForm.RowColor(config, StatusWith(SyncTaskState.Syncing, null, LiveProgress.Empty)));

        Assert.Equal("错误（重试中）", MainForm.StatusCellText(config, StatusWith(SyncTaskState.Error, null, null)));
        Assert.Equal(Color.Firebrick, MainForm.RowColor(config, StatusWith(SyncTaskState.Error, null, null)));

        var disabled = new SyncTaskConfig("任务B", SyncMode.Bidirectional, @"D:\A", @"E:\B") { Enabled = false };
        Assert.Equal("已禁用", MainForm.StatusCellText(disabled, null));
        Assert.Equal(Color.Gray, MainForm.RowColor(disabled, null));
    }

    // ---------- v1.6.0：详情面板空块折叠 ----------

    /// <summary>把窗体真实离屏显示：Control.Visible 的 getter 含父链（父不可见则恒 false），
    /// 断言子控件可见性必须让窗体实际显示；AutoSize 行塌缩也只有在真实布局下才发生。</summary>
    private static void ShowOffscreen(MainForm main)
    {
        main.ShowInTaskbar = false;   // 不打扰任务栏
        main.StartPosition = FormStartPosition.Manual;
        main.Location = new Point(-20000, -20000);
        main.Visible = true;
        Application.DoEvents();
    }

    [Fact]
    public void 无任务数据_日志与失败空块隐藏_不再空占面板高度()
    {
        // 旧实现两个只读文本框恒可见：空置时也各占 ~70-90px，最小窗高下任务列表被挤压
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            ShowOffscreen(main);
            main.RefreshRows([]);
            main.UpdateDetails();

            Assert.False(main.DetailLogVisible, "无内容时日志框应隐藏");
            Assert.False(main.DetailFailuresVisible, "无内容时失败框应隐藏");
        });
    }

    [Fact]
    public void 有失败动作时失败框可见_处理完成后隐藏()
    {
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
                File.WriteAllText(Path.Combine(local, "locked.txt"), "x");
                var configs = new List<SyncTaskConfig>
                {
                    new("任务A", SyncMode.ToRemote, local, remote) { DebounceMs = 100, PollIntervalSec = 1 },
                };
                var configPath = Path.Combine(stateDir, "tasks.json");
                TaskConfigStore.Save(configPath, configs);
                using var orch = new SyncOrchestrator(configPath, Path.Combine(stateDir, "db"));
                // 先加锁再启动：首轮通道才会撞上被占用文件（启动后再锁则文件已同步成功，后续轮无动作）
                var lockStream = new FileStream(Path.Combine(local, "locked.txt"), FileMode.Open,
                    FileAccess.Read, FileShare.None);
                orch.StartAll();
                try
                {
                    using var main = new MainForm(orch);
                    ShowOffscreen(main);
                    main.RefreshRows(configs);
                    main.TaskList.Items[0].Checked = true;

                    Assert.True(WaitUntil(
                        () => orch.Find("任务A")?.Status.Live is { Failures.Count: > 0 }, timeoutMs: 15000),
                        "被占用文件应进失败清单");
                    main.UpdateDetails();

                    Assert.True(main.DetailFailuresVisible, "有失败动作时失败框必须可见");
                    Assert.True(main.DetailLogVisible, "有动作日志时日志框必须可见");

                    lockStream.Dispose();   // 解锁 → 重试节奏（5 秒）内补拷成功 → 失败清零

                    Assert.True(WaitUntil(
                        () => File.Exists(Path.Combine(remote, "locked.txt")) &&
                              orch.Find("任务A")?.Status.Live is { Failures.Count: 0 }, timeoutMs: 15000),
                        "解锁后重试应成功、失败清零");
                    main.UpdateDetails();
                    Assert.False(main.DetailFailuresVisible, "失败清零后失败框应隐藏");
                }
                finally
                {
                    orch.Dispose();
                    lockStream.Dispose();
                }
            });
        }
        finally
        {
            try { Directory.Delete(local, true); } catch { }
            try { Directory.Delete(remote, true); } catch { }
            try { Directory.Delete(stateDir, true); } catch { }
        }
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

    [Fact]
    public void 通道错误_原因上行到详情头部()
    {
        // v1.7.0 P2：根目录不可达等通道级错误此前只显示「错误（重试中）」，
        // 原因（哪个路径、什么异常）不上行——用户无从判断是断网、盘符掉线还是路径配错
        var stateDir = Path.Combine(Path.GetTempPath(), $"datasync-ui-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stateDir);
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                ResetUiState();
                var configs = new List<SyncTaskConfig>
                {
                    new("错误任务", SyncMode.Bidirectional,
                        Path.Combine(stateDir, "不存在的源"), Path.Combine(stateDir, "不存在的目标")),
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
                    main.TaskList.Items[0].Checked = true;
                    Assert.True(WaitUntil(() => orch.Find("错误任务")?.Status.State == SyncTaskState.Error),
                        "任务应进入错误态");
                    main.UpdateDetails();
                    Assert.Contains("错误", main.DetailHeaderText);
                    Assert.Contains("不存在的源", main.DetailHeaderText);   // 原因里的路径必须可见
                }
                finally { orch.Dispose(); }
            });
        }
        finally
        {
            try { Directory.Delete(stateDir, true); } catch { }
        }
    }

    [Fact]
    public void 通道错误_系统权限错误_原因翻译成直白中文()
    {
        // 目录存在但当前账号无权读取：抛出的是系统英文异常，界面上必须是直白中文而非英文原文
        var root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "System Volume Information");
        try { Directory.EnumerateFileSystemEntries(root).FirstOrDefault(); return; }   // 当前账号读得到（如 SYSTEM）：场景不成立
        catch (UnauthorizedAccessException) { }
        var stateDir = Path.Combine(Path.GetTempPath(), $"datasync-ui-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stateDir);
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                ResetUiState();
                var configs = new List<SyncTaskConfig>
                {
                    new("无权任务", SyncMode.Bidirectional, root, Path.Combine(stateDir, "目标")),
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
                    main.TaskList.Items[0].Checked = true;
                    Assert.True(WaitUntil(() => orch.Find("无权任务")?.Status.State == SyncTaskState.Error),
                        "任务应进入错误态");
                    main.UpdateDetails();
                    Assert.Contains("没有访问权限", main.DetailHeaderText);
                    Assert.DoesNotContain("Access to the path", main.DetailHeaderText);
                }
                finally { orch.Dispose(); }
            });
        }
        finally
        {
            try { Directory.Delete(stateDir, true); } catch { }
        }
    }

    [Fact]
    public void 定时刷新_原地更新不重建行_勾选零事件_不重写界面状态()
    {
        // v1.7.0 P2：旧实现每秒 Clear+重建整表（实测：每次刷新重触发 2 次 ItemChecked
        // → 每秒重写 ui-state.json；滚动位置/选中态每秒重置）。原地更新后这些全部归零。
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            var configs = new List<SyncTaskConfig> { Config("任务A"), Config("任务B") };
            main.RefreshRows(configs);
            _ = main.TaskList.Handle;
            main.TaskList.Items[0].Checked = true;   // 用户勾选一次（唯一的合法事件源）

            var before = main.TaskList.Items.Cast<ListViewItem>().Select(i => i.Text).ToArray();
            var events = 0;
            main.TaskList.ItemChecked += (_, _) => events++;
            for (var i = 0; i < 5; i++)
                main.RefreshRows(configs);

            var after = main.TaskList.Items.Cast<ListViewItem>().Select(i => i.Text).ToArray();
            Assert.Equal(before, after);
            Assert.Equal(0, events);   // 刷新不得重触发 ItemChecked（旧实现 5 次刷新触发 10 次）

            // ui-state.json 只由用户操作写入，不因定时刷新重写
            var uiState = Path.Combine(AppPaths.Root, "ui-state.json");
            File.Delete(uiState);
            for (var i = 0; i < 3; i++)
                main.RefreshRows(configs);
            Assert.False(File.Exists(uiState));
        });
    }

    [Fact]
    public void 定时刷新_配置增删按原地增删行()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            main.RefreshRows([Config("任务A"), Config("任务B")]);
            _ = main.TaskList.Handle;
            var itemB = main.TaskList.Items[1];

            main.RefreshRows([Config("任务B"), Config("任务C")]);   // 删 A 增 C，B 保留

            Assert.Equal(2, main.TaskList.Items.Count);
            Assert.Equal("任务B", main.TaskList.Items[0].Text);
            Assert.Equal("任务C", main.TaskList.Items[1].Text);
            Assert.Same(itemB, main.TaskList.Items[0]);   // B 是原地保留，不是重建
        });
    }

    [Fact]
    public void 窗体隐藏到托盘后_刷新计时器停表_显示时恢复()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = new MainForm();
            main.StartPosition = FormStartPosition.Manual;
            main.Location = new Point(-20000, -20000);   // 离屏显示，不打扰桌面
            Assert.False(main.RefreshTimerEnabled, "隐藏时计时器应停止（旧实现托盘状态下仍每秒全量刷新）");

            main.Visible = true;
            Assert.True(main.RefreshTimerEnabled, "显示时计时器应运行");

            main.Visible = false;
            Assert.False(main.RefreshTimerEnabled);
        });
    }

    [Fact]
    public void 状态列宽度_必须容纳待重试文案_不截断()
    {
        // v1.7.0 P1：v1.6.0 新增的「N 项待重试」在 90px 状态列里数字被完全截掉
        // （实测「等待文件变化（3 项待重试）」需 155px）。列宽按实际渲染宽度度量，不凭估算。
        LayoutGateTests.StaRun(() =>
        {
            using var main = new MainForm();
            _ = main.TaskList.Handle;
            var col = main.TaskList.Columns[4];   // 状态列
            foreach (var text in new[] { "等待文件变化（3 项待重试）", "等待文件变化（128 项待重试）" })
            {
                var need = TextRenderer.MeasureText(text, main.TaskList.Font,
                    new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                Assert.True(col.Width >= need + 4,
                    $"状态列宽 {col.Width}px 装不下「{text}」（实际渲染需 {need}px）");
            }
        });
    }
}
