using System.Reflection;
using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// v2.2.0 小白导向界面精简：工具条只留六个常用按钮（其余收进「更多 ▾」）且最小宽度下不换行；
/// 校验进行中详情面板才出现「取消校验」；点选即操作（详情面板与按钮指向同一行）；
/// 新建/修改同步保存时自动检查文件夹；入口、窗口标题与提示语用大白话且同一事物只有一种叫法。
/// </summary>
[Collection("ui-serial")]
public class NoviceUiV22Tests
{
    private static SyncTaskConfig Config(string name)
        => new(name, SyncMode.Bidirectional, @"D:\DataSysDemo\Local", @"E:\DataSysDemo\Remote");

    /// <summary>轮询等待条件成立，超时返回 false（与 MainFormRefreshTests 同口径）。</summary>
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

    private static void ShowOffscreen(Form form)
    {
        form.ShowInTaskbar = false;   // 不打扰任务栏
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-20000, -20000);
        form.Visible = true;
        Application.DoEvents();
    }

    private static T PrivateField<T>(object target, string field)
        => (T)target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    /// <summary>走与「确定」按钮同一条路径（OnOk）；不弹真实对话框，离屏线程上也不依赖句柄可见性。</summary>
    private static void ClickOk(TaskEditDialog dialog)
        => typeof(TaskEditDialog).GetMethod("OnOk", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);

    private static SyncPassResult EmptyPass(string? note = null)
        => new(0, 0, 0, 0, [], []) { ConflictDetails = [], Actions = [], ScanNote = note };

    private static SyncTaskRunner BlockingVerifyRunner(SyncTaskConfig config, string db)
        => new(config, db,
            passOverride: o => !o.VerifyAllContent
                ? EmptyPass()
                // 模拟一次跑不完的校验：只有取消令牌能把它停下
                : o.Cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)) ? EmptyPass("已取消") : EmptyPass("超时"));

    // ---------- 工具条与「更多 ▾」 ----------

    [Fact]
    public void 工具条只留六个常用按钮_其余四项收进更多菜单() => LayoutGateTests.StaRun(() =>
    {
        using var main = new MainForm();
        Assert.Equal(
            ["新建同步", "修改设置", "删除", "立即同步", "暂停", "找回旧文件", "更多 ▾"],
            main.Toolbar.Controls.OfType<Button>().Select(b => b.Text).ToArray());

        var items = main.MoreMenu.Items.OfType<ToolStripMenuItem>().ToArray();
        Assert.Equal(["同步记录", "运行日志", "内容校验…", "开机时自动启动"], items.Select(i => i.Text).ToArray());
        Assert.True(items[3].CheckOnClick, "开机自启是开关项");
    });

    [Fact]
    public void 最小窗口宽度下工具条仍是一行() => LayoutGateTests.StaRun(() =>
    {
        // v2.1 及以前 10 项在最小宽度下折成两行，占掉任务列表一行高度
        using var main = DesignSize.Form(new MainForm());
        ShowOffscreen(main);
        main.Size = main.MinimumSize;
        Application.DoEvents();

        var rows = main.Toolbar.Controls.OfType<Button>().Select(b => b.Top).Distinct().Count();
        Assert.Equal(1, rows);
    });

    // ---------- 内容校验：入口在「更多」，取消在详情面板 ----------

    [Fact]
    public void 校验进行中_详情面板出现取消校验_确认后校验停止且按钮收起()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-ui-verify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "L"));
        Directory.CreateDirectory(Path.Combine(root, "R"));
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                var config = new SyncTaskConfig("校验任务", SyncMode.Bidirectional,
                    Path.Combine(root, "L"), Path.Combine(root, "R")) { DebounceMs = 200, PollIntervalSec = 3600 };
                SyncOrchestrator.RunnerFactoryOverride = BlockingVerifyRunner;   // 静态接缝，ui-serial 内串行
                try
                {
                    var configPath = Path.Combine(root, "tasks.json");
                    TaskConfigStore.Save(configPath, [config]);
                    using var orch = new SyncOrchestrator(configPath, Path.Combine(root, "db"));
                    orch.StartAll();
                    try
                    {
                        var runner = orch.Find("校验任务")!;
                        Assert.True(WaitUntil(() => runner.Status.LastSummary is not null), "等待首轮");

                        using var main = DesignSize.Form(new MainForm(orch));
                        ShowOffscreen(main);   // 子控件 Visible 含父链：窗体不显示时按钮的可见性恒为 false
                        main.RefreshRows([config]);
                        main.TaskList.Items[0].Checked = true;
                        // 与真实程序同一口径：定时器每秒「刷新列表（含菜单项可用态）→ 刷新详情」
                        void Tick() { main.RefreshRows([config]); main.UpdateDetails(); }

                        Tick();
                        Assert.False(main.CancelVerifyButtonVisible, "没在校验时不该出现取消按钮");
                        Assert.True(main.VerifyMenuItemEnabled);

                        Assert.True(runner.TryVerifyContentNow());
                        Assert.True(WaitUntil(() => runner.IsVerifyPendingOrRunning));
                        Tick();
                        Assert.True(main.CancelVerifyButtonVisible,
                            $"校验进行中应在详情面板给出取消按钮（verifying={runner.IsVerifyPendingOrRunning}）");
                        Assert.False(main.VerifyMenuItemEnabled,
                            $"校验进行中不能再发起一次（selected={main.SelectedTaskName()}, verifying={runner.IsVerifyPendingOrRunning}, menu={main.MoreMenu.Items[2].Text}/{main.MoreMenu.Items[2].Enabled}）");

                        main.ConfirmPrompt = (_, _) => false;   // 确认框选「否」：不取消
                        main.ClickCancelVerify();
                        Assert.True(runner.IsVerifyPendingOrRunning, "确认框选否不应取消");

                        main.ConfirmPrompt = (_, _) => true;
                        main.ClickCancelVerify();
                        Assert.True(WaitUntil(() => !runner.IsVerifyPendingOrRunning), "确认后校验应停止");
                        Tick();
                        Assert.False(main.CancelVerifyButtonVisible, "校验结束后取消按钮应收起");
                        Assert.True(main.VerifyMenuItemEnabled);
                    }
                    finally { orch.Dispose(); }
                }
                finally { SyncOrchestrator.RunnerFactoryOverride = null; }
            });
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---------- 点选即操作 ----------

    [Fact]
    public void 点选与勾选不是同一行时_详情面板跟随点选行_取消点选则回退勾选项()
    {
        // 旧规则：工具条按钮作用于点选的行，详情面板却跟随勾选的行——勾着 A 点一下 B，
        // 面板显示 A、「立即同步」「暂停」却作用在 B 上
        var root = Path.Combine(Path.GetTempPath(), $"datasync-ui-track-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "L"));
        Directory.CreateDirectory(Path.Combine(root, "R"));
        try
        {
            LayoutGateTests.StaRun(() =>
            {
                var local = Path.Combine(root, "L");
                var remote = Path.Combine(root, "R");
                var configs = new List<SyncTaskConfig>
                {
                    new("任务A", SyncMode.Bidirectional, local, remote),
                    new("任务B", SyncMode.Bidirectional, local, remote),
                };
                var configPath = Path.Combine(root, "tasks.json");
                TaskConfigStore.Save(configPath, configs);
                using var orch = new SyncOrchestrator(configPath, Path.Combine(root, "db"));
                orch.StartAll();
                try
                {
                    using var main = DesignSize.Form(new MainForm(orch));
                    main.RefreshRows(configs);
                    _ = main.TaskList.Handle;
                    main.TaskList.Items[0].Checked = true;    // 勾选 A（启动时的默认查看项）
                    main.TaskList.Items[1].Selected = true;   // 点选 B
                    main.UpdateDetails();
                    Assert.Equal("任务B", main.SelectedTaskName());
                    Assert.StartsWith("「任务B」", main.DetailHeaderText);

                    main.TaskList.Items[1].Selected = false;  // 没有点选（如刚启动）：回退到勾选项
                    main.UpdateDetails();
                    Assert.StartsWith("「任务A」", main.DetailHeaderText);
                }
                finally { orch.Dispose(); }
            });
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void 勾选一行即选中该行() => LayoutGateTests.StaRun(() =>
    {
        using var main = DesignSize.Form(new MainForm());
        main.RefreshRows([Config("任务A"), Config("任务B")]);
        _ = main.TaskList.Handle;
        main.TaskList.Items[1].Checked = true;

        Assert.True(main.TaskList.Items[1].Selected, "勾选即选中：点选与勾选指向同一个任务");
        Assert.False(main.TaskList.Items[0].Selected);
    });

    // ---------- 新建 / 修改同步：保存时检查文件夹 ----------

    [Fact]
    public void 保存时文件夹不存在_提示并可返回修改或仍然保存() => LayoutGateTests.StaRun(() =>
    {
        // 旧版检查文件夹的是「测试连接」按钮，「确定」不看文件夹在不在——小白直接点确定，
        // 路径写错了要等任务报错才发现
        using var dialog = new TaskEditDialog(null, []);
        PrivateField<TextBox>(dialog, "_name").Text = "新任务";
        PrivateField<TextBox>(dialog, "_localPath").Text = @"C:\已有";
        PrivateField<TextBox>(dialog, "_remotePath").Text = @"Z:\没连上";
        dialog.DirectoryExistsOverride = path => path == @"C:\已有";
        var prompts = new List<string>();
        dialog.MissingFolderPrompt = message => { prompts.Add(message); return true; };   // 「是」= 返回修改

        ClickOk(dialog);
        Assert.NotEqual(DialogResult.OK, dialog.DialogResult);   // 「是」= 回去修改：没有保存
        Assert.Equal("", dialog.Config.LocalPath);                 // Config 仍是构造时的默认值
        var prompt = Assert.Single(prompts);
        Assert.Contains(@"Z:\没连上", prompt);
        Assert.DoesNotContain(@"C:\已有", prompt);        // 只报找不到的那一个
        Assert.Contains("仍然保存", prompt);

        dialog.MissingFolderPrompt = _ => false;          // 「否」= 仍然保存（网络盘暂时没连上时也要能先存）
        ClickOk(dialog);
        Assert.Equal(DialogResult.OK, dialog.DialogResult);
        Assert.Equal(@"C:\已有", dialog.Config.LocalPath);   // 「否」= 仍然保存：填的内容原样保存
    });

    [Fact]
    public void 保存时两个文件夹都在_不提示直接保存() => LayoutGateTests.StaRun(() =>
    {
        using var dialog = new TaskEditDialog(null, []);
        PrivateField<TextBox>(dialog, "_name").Text = "新任务";
        PrivateField<TextBox>(dialog, "_localPath").Text = @"C:\数据";
        PrivateField<TextBox>(dialog, "_remotePath").Text = @"Z:\数据";
        dialog.DirectoryExistsOverride = _ => true;
        var prompts = 0;
        dialog.MissingFolderPrompt = _ => { prompts++; return true; };

        ClickOk(dialog);
        Assert.Equal(0, prompts);
        Assert.Equal(DialogResult.OK, dialog.DialogResult);
        Assert.Equal(@"Z:\数据", dialog.Config.RemotePath);
    });

    // ---------- 大白话文案：同一事物只有一种叫法 ----------

    [Fact]
    public void 找回旧文件_窗口标题与入口同名_还原此版本能用时为主按钮() => LayoutGateTests.StaRun(() =>
    {
        using var history = new HistoryForm("样例任务", Path.Combine(Path.GetTempPath(), "datasync-novice-history"),
            @"C:\数据A", @"C:\数据B", restoreTrigger: (_, _) => true, restoreVersionTrigger: _ => true);
        Assert.StartsWith("找回旧文件", history.Text);

        // 「还原此版本」是这个窗口的主操作：能用时上强调色一眼可见；不能用时回到普通按钮的样子
        //（没选版本时它一直是禁用的，灰字的绿按钮会一直挂在那儿）
        using var button = new Button();
        HistoryForm.StyleRestoreButton(button, enabled: true);
        Assert.Equal(UiTheme.Accent, button.BackColor);
        Assert.Equal(Color.White, button.ForeColor);
        HistoryForm.StyleRestoreButton(button, enabled: false);
        Assert.NotEqual(UiTheme.Accent, button.BackColor);
    });

    [Fact]
    public void 同步记录与运行日志_窗口标题与菜单项同名() => LayoutGateTests.StaRun(() =>
    {
        using var log = new LogForm();
        Assert.Equal("运行日志", log.Text);
        using var result = new SyncResultForm();
        Assert.Equal("同步记录", result.Text);
    });

    [Fact]
    public void 大白话文案_失败后的按钮与建议都说立即重试()
    {
        Assert.Equal("立即重试", MainForm.RescanButtonText(false));
        Assert.Equal("重试还原", MainForm.RescanButtonText(true));
        Assert.Contains("立即重试", SyncExecutor.DescribeAdvice(new Exception("未知错误")));

        var live = new LiveProgress(SyncProgressPhase.Idle, 0, 0, null, [], [],
            ScanErrors: [new ScanError("locked", false, "读不出来")]);
        var rows = MainForm.BuildFailureCardRows(live, out _);
        Assert.Contains("立即重试", rows[0].Advice);
        Assert.DoesNotContain("重新扫描同步", rows[0].Advice);
    }
}
