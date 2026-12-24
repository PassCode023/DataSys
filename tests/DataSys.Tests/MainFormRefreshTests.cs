using DataSys.App;
using DataSys.App.Gate;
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

    // ---------- v2.0.3：配置无效/启动失败的任务在界面可见 ----------

    [Fact]
    public void 无法启动的任务_状态文本着色与图标映射()
    {
        var config = Config("坏任务");
        var configError = "配置无效：本地路径不能为空。";
        var startupError = "启动失败：状态库损坏";

        Assert.Equal("配置错误", MainForm.StatusCellText(config, null, configError));
        Assert.Equal(UiTheme.Error, MainForm.RowColor(config, null, configError));
        Assert.Equal("error", MainForm.StateIconKey(config, SyncTaskState.Idle, configError));

        Assert.Equal("启动失败", MainForm.StatusCellText(config, null, startupError));
        Assert.Equal(UiTheme.Error, MainForm.RowColor(config, null, startupError));
        Assert.Equal("error", MainForm.StateIconKey(config, SyncTaskState.Idle, startupError));

        Assert.Equal("配置错误：本地路径不能为空。", MainForm.TaskErrorHeadline(configError));
        Assert.Equal("启动失败：状态库损坏", MainForm.TaskErrorHeadline(startupError));
        Assert.Equal("配置错误：路径格式无效", MainForm.TaskErrorHeadline("路径格式无效"));   // 校验兜底文本（无前缀）

        // 无错误时原语义不变
        Assert.Equal("等待文件变化", MainForm.StatusCellText(config, null, null));
        Assert.Null(MainForm.RowColor(config, null, null));
        Assert.Equal("run", MainForm.StateIconKey(config, SyncTaskState.Idle, null));

        // v2.0.3：还原失败时的重试入口按钮文案（v2.2.0「重新扫描同步」改名「立即重试」）
        Assert.Equal("重试还原", MainForm.RescanButtonText(true));
        Assert.Equal("立即重试", MainForm.RescanButtonText(false));
    }

    [Fact]
    public void 配置无效任务_列表显示配置错误_详情头部给出具体原因()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"datasync-ui-cfgerr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stateDir);
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                ResetUiState();
                var remote = Path.Combine(stateDir, "远程");
                Directory.CreateDirectory(remote);
                var bad = new SyncTaskConfig("坏任务", SyncMode.ToRemote, "", remote);
                var configPath = Path.Combine(stateDir, "tasks.json");
                TaskConfigStore.Save(configPath, [bad]);
                using var orch = new SyncOrchestrator(configPath, Path.Combine(stateDir, "db"));
                orch.StartAll();
                try
                {
                    Assert.Null(orch.Find("坏任务"));
                    Assert.Contains("配置无效", orch.GetTaskError("坏任务"));

                    using var main = DesignSize.Form(new MainForm(orch));
                    main.RefreshRows([bad]);
                    _ = main.TaskList.Handle;
                    var row = main.TaskList.Items[0];
                    Assert.Equal("配置错误", row.SubItems[4].Text);
                    Assert.Equal(UiTheme.Error, row.ForeColor);
                    Assert.Equal("error", row.ImageKey);

                    main.TaskList.Items[0].Checked = true;
                    main.UpdateDetails();
                    Assert.Contains("「坏任务」", main.DetailHeaderText);
                    Assert.Contains("配置错误", main.DetailHeaderText);
                    Assert.Contains("本地路径不能为空", main.DetailHeaderText);
                    Assert.Contains("修改设置", main.DetailCurrentText);   // v2.2.0：按钮改名「编辑→修改设置」

                    // 修正配置并重载后错误状态清除、任务正常启动
                    var good = bad with { LocalPath = Path.Combine(stateDir, "本地") };
                    Directory.CreateDirectory(good.LocalPath);
                    TaskConfigStore.Save(configPath, [good]);
                    orch.Reload();
                    Assert.NotNull(orch.Find("坏任务"));
                    Assert.Null(orch.GetTaskError("坏任务"));
                    main.RefreshRows([good]);
                    Assert.NotEqual("配置错误", main.TaskList.Items[0].SubItems[4].Text);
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
    public void 行首图标_随任务状态与启用变化()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = DesignSize.Form(new MainForm());
            var disabled = new SyncTaskConfig("任务B", SyncMode.Bidirectional, @"D:\A", @"E:\B") { Enabled = false };
            main.RefreshRows([Config("任务A"), disabled]);

            Assert.Equal("run", main.TaskList.Items[0].ImageKey);      // 启用任务=蓝色箭头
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
            using var main = DesignSize.Form(new MainForm());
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
            using var main = DesignSize.Form(new MainForm());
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

            using (var first = DesignSize.Form(new MainForm()))
            {
                first.RefreshRows(configs);
                _ = first.TaskList.Handle;                // 离屏无句柄时 ItemChecked 不触发，须先建句柄（生产窗体恒有）
                first.TaskList.Items[1].Checked = true;   // ItemChecked → 写 ui-state
            }

            using (var second = DesignSize.Form(new MainForm()))   // 模拟重启后的新窗口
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
        Assert.Equal(UiTheme.Error, MainForm.RowColor(config, StatusWith(SyncTaskState.Error, null, null)));

        var disabled = new SyncTaskConfig("任务B", SyncMode.Bidirectional, @"D:\A", @"E:\B") { Enabled = false };
        Assert.Equal("已禁用", MainForm.StatusCellText(disabled, null));
        Assert.Equal(UiTheme.TextSecondary, MainForm.RowColor(disabled, null));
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
            using var main = DesignSize.Form(new MainForm());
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
                    using var main = DesignSize.Form(new MainForm(orch));
                    ShowOffscreen(main);
                    main.RefreshRows(configs);
                    main.TaskList.Items[0].Checked = true;

                    Assert.True(WaitUntil(
                        () => orch.Find("任务A")?.Status.Live is { Failures.Count: > 0 }, timeoutMs: 15000),
                        "被占用文件应进失败清单");
                    main.UpdateDetails();

                    Assert.True(main.DetailFailuresVisible, "有失败动作时失败框必须可见");
                    Assert.True(main.DetailLogVisible, "有动作日志时日志框必须可见");
                    var adviceCell = main.FailureGrid.Rows[0].Cells[2].FormattedValue?.ToString();
                    Assert.Contains("关闭正在使用该文件的程序", adviceCell);   // v2.1 B4：失败动作自带可行动建议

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

    // ---------- v1.7.5：扫描错误（读不出来的目录）不阻塞同步 + 「重新扫描同步」 ----------

    /// <summary>v2.1 B4：失败卡片数据源（位置/原因/建议三列）——读不出来的目录在前、未知文件次之、
    /// 失败动作在后；摘要行给出总数与下次重试提示；空时折叠。</summary>
    [Fact]
    public void 失败卡片行_目录在前未知文件次之失败动作在后_摘要与上限()
    {
        var scan = new LiveProgress(SyncProgressPhase.Idle, 0, 0, null, [],
            [], NextRetryHint: "失败动作将于 5 秒后自动重试（退避节奏 5秒→15秒→45秒→5分钟）",
            ScanErrors:
            [
                new ScanError("vault", OnLocalSide: false, Reason: @"没有访问权限：Z:\vault"),
                new ScanError("本地库", OnLocalSide: true, Reason: @"网络错误：C:\本地库"),
            ]);

        var rows = MainForm.BuildFailureCardRows(scan, out var hidden);
        Assert.Equal(2, rows.Count);
        Assert.Equal(0, hidden);
        Assert.Equal("【远程】vault", rows[0].Location);
        Assert.Equal(@"没有访问权限：Z:\vault", rows[0].Reason);
        Assert.Contains("立即重试", rows[0].Advice);
        Assert.Equal("【本地】本地库", rows[1].Location);
        Assert.Equal(
            "⚠ 2 项待处理 · 失败动作将于 5 秒后自动重试（退避节奏 5秒→15秒→45秒→5分钟）",
            MainForm.BuildFailureSummary(scan));

        var both = MainForm.BuildFailureCardRows(scan with
        {
            Failures = [new FailedAction(new ActionItem(ActionKind.CopyToRemote, "a.txt", null), "被占用")],
        }, out _);
        Assert.Equal(3, both.Count);
        Assert.Equal("a.txt", both[2].Location);   // 整段子树未处理的排在前面
        Assert.Equal("被占用", both[2].Reason);
        Assert.Contains("运行日志", both[2].Advice);   // 旧失败动作无建议时回退通用建议（v2.2.0 改说运行日志/立即重试）

        Assert.Empty(MainForm.BuildFailureCardRows(LiveProgress.Empty, out hidden));
        Assert.Equal("", MainForm.BuildFailureSummary(LiveProgress.Empty));

        var many = new LiveProgress(SyncProgressPhase.Idle, 0, 0, null, [],
            Enumerable.Range(0, 205)
                .Select(i => new FailedAction(new ActionItem(ActionKind.CopyToRemote, $"f{i}.txt", null), "被占用"))
                .ToList());
        var capped = MainForm.BuildFailureCardRows(many, out hidden);
        Assert.Equal(200, capped.Count);
        Assert.Equal(5, hidden);   // 上限 200 行，尾行「另有 N 个」由 UI 追加
    }

    /// <summary>v1.9：哈希/内容裁决暂时读不了的文件（被占用等）上行到失败卡片（目录之后、失败动作之前）。</summary>
    [Fact]
    public void 失败卡片行_暂时读不了的文件_带原因与建议()
    {
        var live = new LiveProgress(SyncProgressPhase.Idle, 0, 0, null, [], [],
            NextRetryHint: "将于 15 秒后自动重试（退避节奏 5秒→15秒→45秒→5分钟）",
            UnknownFiles: ["占用中.docx", "被锁.bin"]);

        var rows = MainForm.BuildFailureCardRows(live, out _);
        Assert.Equal(2, rows.Count);
        Assert.Equal("占用中.docx", rows[0].Location);
        Assert.Contains("暂时读不了", rows[0].Reason);
        Assert.Contains("关闭正在使用该文件的程序", rows[0].Advice);
        Assert.Equal("被锁.bin", rows[1].Location);

        // 与目录/失败动作同框时顺序：目录 → 未知文件 → 失败动作
        var all = MainForm.BuildFailureCardRows(live with
        {
            ScanErrors = [new ScanError("vault", false, "网络错误")],
            Failures = [new FailedAction(new ActionItem(ActionKind.CopyToRemote, "a.txt", null), "被占用")],
        }, out _);
        Assert.Equal(4, all.Count);
        Assert.Equal("【远程】vault", all[0].Location);
        Assert.Equal("占用中.docx", all[1].Location);
        Assert.Equal("a.txt", all[3].Location);
    }

    /// <summary>v1.9：轮摘要的待重试计数必须包含暂时读不了的文件——任务行橙色「N 项待重试」
    /// 与红框同口径（旧实现只计失败动作+读不出的目录，未知文件轮任务行仍显示绿箭）。</summary>
    [Fact]
    public void 轮摘要待重试计数_包含暂时读不了的文件()
    {
        var result = new SyncPassResult(1, 0, 0, 0,
            [new FailedAction(new ActionItem(ActionKind.CopyToRemote, "a.txt", null), "被占用")], [])
        {
            ScanErrors = [new ScanError("vault", false, "网络错误")],
            UnknownFiles = ["占用中.docx", "被锁.bin"],
        };
        var summary = SyncPassSummary.From(DateTime.UtcNow, result);
        Assert.Equal(1 + 1 + 2, summary.Failed);
    }

    /// <summary>现场闭环（v1.7.4：一个目录读不出来 → 整轮作废、从头重扫，一个文件都同步不了）：
    /// 读不出来的目录进提示框、按钮出现，其余文件照常落位；点按钮立即重跑；目录恢复后自动补齐、提示收起。</summary>
    [Fact]
    public void 读不出来的目录_其余文件照常同步_提示框与重新扫描按钮出现_点按钮立即重跑_解决后收起()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"datasync-ui-scan-{Guid.NewGuid():N}");
        var local = Path.Combine(stateDir, "l");
        var remote = Path.Combine(stateDir, "r");
        Directory.CreateDirectory(Path.Combine(local, "locked"));
        Directory.CreateDirectory(Path.Combine(remote, "locked"));
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                ResetUiState();
                File.WriteAllText(Path.Combine(local, "new.txt"), "new");
                File.WriteAllText(Path.Combine(local, "locked", "x.txt"), "x");
                var configs = new List<SyncTaskConfig>
                {
                    new("任务A", SyncMode.ToRemote, local, remote) { DebounceMs = 100, PollIntervalSec = 3600 },
                };
                var configPath = Path.Combine(stateDir, "tasks.json");
                TaskConfigStore.Save(configPath, configs);
                using var orch = new SyncOrchestrator(configPath, Path.Combine(stateDir, "db"));
                using var main = DesignSize.Form(new MainForm(orch));
                ShowOffscreen(main);
                // 先让远程目录读不出来，再启动任务：首轮通道面对的才是现场场景（目录已经在那儿、读不了）。
                // 顺序反过来的话，改权限本身会触发一轮正常的文件变动同步，验证不到「首轮扫不到也照常同步」
                var deny = AclDeny.List(Path.Combine(remote, "locked"));
                SyncTaskRunner runner = null!;
                try
                {
                    orch.StartAll();
                    runner = orch.Find("任务A")!;
                    main.RefreshRows(configs);
                    main.TaskList.Items[0].Checked = true;

                    // 远程有目录读不出来：首轮就照常把其余文件落位，读不出来的目录进提示框，按钮出现
                    Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "new.txt"))
                                               && runner.Status.Live is { ScanErrors.Count: 1 }),
                        "远程有目录读不出来，其余文件也应照常同步");
                    Assert.Equal(1, runner.Status.LastSummary!.Copied);   // 是首轮通道同步的，不是后面哪一轮补的
                    main.RefreshRows(configs);
                    main.UpdateDetails();

                    Assert.True(main.DetailFailuresVisible);
                    Assert.Contains("⚠ 1 项待处理", main.FailureSummaryText);
                    Assert.True(main.FailureGrid.Rows.Count >= 1, "失败卡片应有数据行");
                    var card = main.FailureGrid.Rows[0].Cells.Cast<DataGridViewCell>()
                        .Select(c => c.FormattedValue?.ToString()).ToArray();
                    Assert.Equal("【远程】locked", card[0]);
                    Assert.Contains("locked", card[1]);
                    Assert.Contains("立即重试", card[2]);
                    Assert.True(main.RescanButtonVisible, "有问题时应给出「立即重试」按钮");
                    Assert.Equal("等待文件变化（1 项待重试）", main.TaskList.Items[0].SubItems[4].Text);
                    Assert.Equal(MainForm.RetryOrange, main.TaskList.Items[0].ForeColor);

                    // 按钮可见的状态下截图留档（交付前人工目检），常规与最小窗口尺寸各一张；布局门禁的两个扫描照样要过
                    var normalSize = main.Size;
                    foreach (var (size, suffix) in new[] { (normalSize, ""), (main.MinimumSize, "-min") })
                    {
                        main.Size = size;
                        Application.DoEvents();
                        main.UpdateDetails();
                        if (TestBootstrap.ScreenshotPath($"main-scan-error-rescan{suffix}.png") is { } shot)
                            main.CaptureScreenshot(shot);
                        Assert.Empty(LayoutOverlapScanner.Scan(main));
                        Assert.Empty(LayoutOverlapScanner.ScanTruncations(main));
                    }
                }
                finally
                {
                    deny.Dispose();   // 目录恢复可读
                }

                // 目录恢复后点「重新扫描同步」：立即重跑一轮，落下的文件马上补齐（不等自动重试——退避节奏可能已经
                // 走到几十秒甚至几分钟；自动重试补齐另有运行时层测试覆盖），提示框与按钮随之收起
                var startedBefore = runner.Status.Live!.PassStartedUtc;
                main.UpdateDetails();
                Assert.True(main.RescanButtonVisible, "还没重扫之前问题清单与按钮应该还在");
                main.ClickRescan();
                Assert.True(WaitUntil(() => runner.Status.Live?.PassStartedUtc != startedBefore, timeoutMs: 1500),
                    "点按钮应立即重跑一轮同步");
                Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "locked", "x.txt"))
                                           && runner.Status.Live is { ScanErrors.Count: 0 }, timeoutMs: 15000),
                    "目录恢复后点按钮应立即补齐落下的文件");

                main.UpdateDetails();
                Assert.False(main.RescanButtonVisible, "问题解决后按钮应收起");
                Assert.False(main.DetailFailuresVisible);
            });
        }
        finally
        {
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
            using var main = DesignSize.Form(new MainForm());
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
            using var main = DesignSize.Form(new MainForm());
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
                    using var main = DesignSize.Form(new MainForm(orch));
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
                    using var main = DesignSize.Form(new MainForm(orch));
                    main.RefreshRows(configs);
                    _ = main.TaskList.Handle;
                    main.TaskList.Items[0].Checked = true;
                    Assert.True(WaitUntil(() => orch.Find("错误任务")?.Status.State == SyncTaskState.Error),
                        "任务应进入错误态");
                    main.UpdateDetails();
                    Assert.Contains("错误", main.DetailHeaderText);
                    Assert.Contains("不存在的源", main.DetailInfoText);   // 原因里的路径必须可见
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
                    using var main = DesignSize.Form(new MainForm(orch));
                    main.RefreshRows(configs);
                    _ = main.TaskList.Handle;
                    main.TaskList.Items[0].Checked = true;
                    Assert.True(WaitUntil(() => orch.Find("无权任务")?.Status.State == SyncTaskState.Error),
                        "任务应进入错误态");
                    main.UpdateDetails();
                    Assert.Contains("没有访问权限", main.DetailInfoText);
                    Assert.Contains("System Volume Information", main.DetailInfoText);   // 哪个目录读不了，必须看得到
                    Assert.DoesNotContain("Access to the path", main.DetailInfoText);
                }
                finally { orch.Dispose(); }
            });
        }
        finally
        {
            try { Directory.Delete(stateDir, true); } catch { }
        }
    }

    // ---------- 悬浮显示（v1.7.3）：任务列表列宽固定，长任务名 / 长路径会被省略号截断 ----------

    private const string LongLocalPath = @"D:\很长的目录名\还有更长的子目录\再深一层\以及最后一层\本地路径.txt";

    /// <summary>离屏显示主窗体并放入一行任务，返回各列单元格内的一个点（HitTest 需要已建句柄、已排版的真实列表）。</summary>
    private static (MainForm Main, Point Name, Point Mode, Point Local) ShownMainWithRow(SyncTaskConfig config)
    {
        var main = DesignSize.Form(new MainForm());
        main.StartPosition = FormStartPosition.Manual;
        main.Location = new Point(-20000, -20000);
        main.Show();                 // 屏幕外
        Application.DoEvents();
        main.RefreshRows([config]);
        var list = main.TaskList;
        int X(int column) { var x = 0; for (var i = 0; i < column; i++) x += list.Columns[i].Width; return x + 25; }
        return (main, new Point(X(0), 8), new Point(X(1), 8), new Point(X(2), 8));
    }

    [Fact]
    public void 任务列表_被截断的长路径_悬浮提示给出完整路径()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            var (main, _, _, local) = ShownMainWithRow(new SyncTaskConfig("t", SyncMode.Bidirectional, LongLocalPath, @"E:\dst"));
            using (main)
            {
                Assert.Equal(LongLocalPath, MainForm.ListTooltipFor(main.TaskList, local));
            }
        });
    }

    [Fact]
    public void 任务列表_内容完整可见的单元格_不出悬浮提示()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            var (main, name, mode, _) = ShownMainWithRow(new SyncTaskConfig("短任务", SyncMode.Bidirectional, LongLocalPath, @"E:\dst"));
            using (main)
            {
                Assert.Null(MainForm.ListTooltipFor(main.TaskList, name));   // 「短任务」放得下
                Assert.Null(MainForm.ListTooltipFor(main.TaskList, mode));   // 「双向同步」放得下
            }
        });
    }

    [Fact]
    public void 任务列表_很长的任务名_悬浮提示给出完整名称()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            var longName = "这是一个非常非常长的任务名称用来验证悬浮提示会显示完整内容";
            var (main, name, _, _) = ShownMainWithRow(new SyncTaskConfig(longName, SyncMode.Bidirectional, @"E:\dst", @"E:\dst2"));
            using (main)
            {
                Assert.Equal(longName, MainForm.ListTooltipFor(main.TaskList, name));
            }
        });
    }

    [Fact]
    public void 任务列表_鼠标移动时提示随单元格切换_移到完整单元格则清除()
    {
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            var (main, name, mode, local) = ShownMainWithRow(new SyncTaskConfig("t", SyncMode.Bidirectional, LongLocalPath, @"E:\dst"));
            using (main)
            {
                var onMove = typeof(Control).GetMethod("OnMouseMove", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                void Hover(Point p) => onMove.Invoke(main.TaskList, new object[] { new MouseEventArgs(MouseButtons.None, 0, p.X, p.Y, 0) });

                Hover(local);
                Assert.Equal(LongLocalPath, main.ListTooltipText);
                Hover(mode);
                Assert.Equal("", main.ListTooltipText);   // 完整可见的单元格：不提示
                Hover(local);
                Assert.Equal(LongLocalPath, main.ListTooltipText);
            }
        });
    }

    [Fact]
    public void 详情头部文字放不下时_显示省略号且悬浮显示全文_放得下时不提示()
    {
        // v1.7.3：详情头部是固定高度的单行标签，任务名一长文字就被硬切掉（连省略号都没有），也无从知道全文
        var stateDir = Path.Combine(Path.GetTempPath(), $"datasync-ui-tip-{Guid.NewGuid():N}");
        var local = Path.Combine(stateDir, "l");
        var remote = Path.Combine(stateDir, "r");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                ResetUiState();
                // v2.1 B3：详情头部只留「任务名+阶段词」（旧版还拼着整段摘要），要验证放不下需要更长的名字
                var longName = string.Concat(Enumerable.Repeat("这是一个非常非常长的任务名称用来验证详情头部放不下时会显示省略号并且悬浮能看到全文的用例", 3));
                var configs = new List<SyncTaskConfig>
                {
                    new(longName, SyncMode.ToRemote, local, remote) { PollIntervalSec = 3600 },
                };
                File.WriteAllText(Path.Combine(local, "done.txt"), "done");
                var configPath = Path.Combine(stateDir, "tasks.json");
                TaskConfigStore.Save(configPath, configs);
                using var orch = new SyncOrchestrator(configPath, Path.Combine(stateDir, "db"));
                orch.StartAll();
                try
                {
                    using var main = DesignSize.Form(new MainForm(orch));
                    main.StartPosition = FormStartPosition.Manual;
                    main.Location = new Point(-20000, -20000);
                    main.Show();
                    Application.DoEvents();
                    main.RefreshRows(configs);
                    _ = main.TaskList.Handle;
                    main.TaskList.Items[0].Checked = true;
                    Assert.True(WaitUntil(() => orch.Find(longName)?.Status.LastPassAtUtc is not null), "首轮应完成");
                    main.UpdateDetails();

                    // 文字比标签宽 → 省略号 + 悬浮全文；且不算「截断」（有明确的省略号信号）
                    Assert.True(main.DetailHeaderOverflows, "这么长的任务名应放不下");
                    Assert.Equal(main.DetailHeaderText, main.DetailHeaderTip);
                    Assert.Empty(LayoutOverlapScanner.ScanTruncations(main).Where(t => t.Text == main.DetailHeaderText));

                    main.Size = main.MinimumSize;   // 最小窗口下更放不下：同样成立
                    Application.DoEvents();
                    main.UpdateDetails();
                    Assert.Equal(main.DetailHeaderText, main.DetailHeaderTip);

                    // 放得下的短任务：不提示
                    var shortConfigs = new List<SyncTaskConfig> { new("短任务", SyncMode.ToRemote, local, remote) { PollIntervalSec = 3600 } };
                    TaskConfigStore.Save(configPath, shortConfigs);
                    orch.Reload();
                    main.RefreshRows(shortConfigs);
                    _ = main.TaskList.Handle;
                    main.TaskList.Items[0].Checked = true;
                    Assert.True(WaitUntil(() => orch.Find("短任务")?.Status.LastPassAtUtc is not null), "短任务首轮应完成");
                    main.UpdateDetails();
                    Assert.False(main.DetailHeaderOverflows);
                    Assert.Equal("", main.DetailHeaderTip);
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
    public void 冲突表一次绑定上万行也在一秒级内_行高自适应只对屏幕上看得见的行做()
    {
        // v1.7.3 实测：「所有行都按内容算行高」模式下每加一行都要把已有行全部重算一遍，2 万行要 21 秒，界面全程卡死
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = DesignSize.Form(new MainForm());
            main.StartPosition = FormStartPosition.Manual;
            main.Location = new Point(-20000, -20000);
            main.Show();
            Application.DoEvents();
            // 与生产顺序一致：UpdateDetailsCore 先把冲突表设为可见再绑定——表格不可见时框架会跳过行高计算，
            // 那样测出来的快是假的
            main.ConflictGrid.Visible = true;
            Application.DoEvents();
            var now = DateTime.UtcNow;
            var many = Enumerable.Range(0, 10_000)
                .Select(i => new ConflictResult($"文件{i}.txt", "两端各自修改过", "本地", now, "远程",
                    $"冲突样例-{i}.conflict-20261125-085653.txt", Synced: true))
                .ToList();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            main.BindConflicts(many);
            sw.Stop();

            Assert.Equal(10_000, main.ConflictGrid.Rows.Count);
            Assert.True(sw.ElapsedMilliseconds < 3000, $"绑定 1 万行冲突用了 {sw.ElapsedMilliseconds} ms（界面会卡住这么久）");
        });
    }

    [Fact]
    public void 定时刷新_原地更新不重建行_勾选零事件_不重写界面状态()
    {
        // v1.7.0 P2：旧实现每秒 Clear+重建整表（实测：每次刷新重触发 2 次 ItemChecked
        // → 每秒重写 ui-state.json；滚动位置/选中态每秒重置）。原地更新后这些全部归零。
        LayoutGateTests.StaRun(() =>
        {
            ResetUiState();
            using var main = DesignSize.Form(new MainForm());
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
            using var main = DesignSize.Form(new MainForm());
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
            using var main = DesignSize.Form(new MainForm());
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
            using var main = DesignSize.Form(new MainForm());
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
