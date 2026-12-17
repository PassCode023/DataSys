using System.Diagnostics;
using System.Text;
using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// 整个测试进程的数据目录固定重定向到临时沙盒（ModuleInitializer 先于一切测试触碰 AppPaths），
/// 任何测试都不会读写用户真实 %APPDATA%。测试进程启动时清扫各测试类遗留在 %TEMP% 的
/// datasync-* 旧产物（v1.7.2：此前从不清理，已积数千个），退出时清掉本次沙盒。
/// </summary>
internal static class TestBootstrap
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Init()
    {
        SweepStaleTestArtifacts();   // 必须在启动时做：进程退出阶段只给退出处理很短的时间，删几千个文件会被中途掐断
        var home = Path.Combine(Path.GetTempPath(), $"datasync-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("DATASYS_HOME", home);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(home, true); } catch { } };
    }

    /// <summary>
    /// 清扫 %TEMP% 下超过 1 小时没改动过的测试遗留物（datasync-* 与 v1.8.1 前的 e2e-*——
    /// 旧 E2EDemoDrivesTests 每跑一次漏 5 个从不清理）。留一小时余量：
    /// 另一个测试进程可能正在运行，它的临时文件必须原样保留。
    /// </summary>
    private static void SweepStaleTestArtifacts()
    {
        // 清扫只是顺手维护：%TEMP% 不可用等任何异常都不能让整个测试进程起不来
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            // 先取完整清单再删：边枚举边删除会让目录枚举提前结束、漏掉条目
            var paths = Directory.GetFileSystemEntries(Path.GetTempPath(), "datasync-*")
                .Concat(Directory.GetFileSystemEntries(Path.GetTempPath(), "e2e-*"));
            foreach (var path in paths)
            {
                try
                {
                    var isDir = Directory.Exists(path);
                    var lastWrite = isDir ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
                    if (lastWrite > cutoff) continue;
                    if (isDir) Directory.Delete(path, true);
                    else File.Delete(path);
                }
                catch
                {
                    // 被占用/无权限：留着下次再清
                }
            }
        }
        catch
        {
            // 清不了就算了，不影响测试本身
        }
    }

    /// <summary>仓库内 verify\screenshots\ 的截图路径（从测试输出目录向上找 DataSys.slnx）。
    /// 找不到仓库（从别处运行）时返回 null，调用方跳过留档。</summary>
    internal static string? ScreenshotPath(string fileName)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "DataSys.slnx"))) continue;
            var shots = Path.Combine(dir.FullName, "verify", "screenshots");
            Directory.CreateDirectory(shots);
            return Path.Combine(shots, fileName);
        }
        return null;
    }
}

/// <summary>
/// 本机全流程 E2E（用户实测口径）：在与生产一致的 Application.Run 消息泵里，屏幕外驱动**真实窗体**——
/// 点「新增」→ 真实对话框里填路径 → 确定 → 任务行自动勾选 → 点「立即同步」不得弹「请先选中一个任务」
/// → 文件真实从沙盒盘子目录复制到 E:\TestDes 下的对应子目录。全程窗口定位屏幕外，不打扰前台；
/// 数据走 DATASYS_HOME 沙盒；任务只指向每个用例独占的子目录（见 SandboxSrcRoot 处注释），不碰用户的文件。
/// </summary>
[Collection("ui-serial")]
public sealed class LocalJourneyE2ETests : IDisposable
{
    private const string TaskName = "测试任务";
    // 用户指定的沙盒盘（D:\TestSrc / E:\TestDes）。每个测试用例在其中独占一个子目录，任务只同步这个子目录，
    // 测试绝不读写根目录下用户自己的文件——此前任务直接指向根目录且用空基线，一旦两端恰好不一致，
    // 「跑一遍测试」就会替用户裁决这些差异（复制、覆盖、留冲突副本）
    private const string SandboxSrcRoot = @"D:\TestSrc";
    private const string SandboxDstRoot = @"E:\TestDes";
    private const string JourneyFolderPrefix = ".datasync-journey-";
    private readonly string _src;
    private readonly string _dst;
    private const string ProbeFile = "journey-本机实测.txt";

    public LocalJourneyE2ETests()
    {
        var runId = Guid.NewGuid().ToString("N");
        _src = Path.Combine(SandboxSrcRoot, JourneyFolderPrefix + runId);
        _dst = Path.Combine(SandboxDstRoot, JourneyFolderPrefix + runId);
        Directory.CreateDirectory(_src);
        Directory.CreateDirectory(_dst);
        File.WriteAllText(Path.Combine(_src, ProbeFile), DateTime.Now.ToString("yyyyMMdd-HHmmss"));
    }

    public void Dispose()
    {
        // 用完即清：不在用户的沙盒盘上留下任何东西（泄漏的 runner 仍占用文件时删不掉，留给下次人工清理）
        foreach (var dir in new[] { _src, _dst })
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void 全流程_新增对话框到立即同步真实落盘()
    {
        if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);   // 沙盒配置从空开始

        string? autoChecked = null;
        bool runnerStarted = false, copied = false;
        var timeline = new List<string>();
        SyncOrchestrator? orchestrator = null;

        RunJourney((owner, popups) =>
        {
            orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir);
            var main = Offscreen<MainForm>(() => new MainForm(orchestrator));
            main.Show(owner);

            var pump = new System.Windows.Forms.Timer { Interval = 120 };
            var sw = Stopwatch.StartNew();
            var stage = 0;
            pump.Tick += (_, _) =>
            {
                try
                {
                    if (sw.Elapsed > TimeSpan.FromSeconds(25))
                        throw new TimeoutException("旅程超时");
                    switch (stage)
                    {
                        case 0:   // 点真实「新增」——ShowDialog 阻塞在本 tick，模态期间的 tick 走 case 1
                            stage = 1;
                            FindDescendantButton(main, "新增")!.PerformClick();
                            stage = 2;   // 模态已解除
                            break;

                        case 1:   // 模态循环内：真实对话框已打开，填字段后点「确定」
                            var dialog = Application.OpenForms.OfType<TaskEditDialog>().LastOrDefault();
                            if (dialog is null) return;
                            SetDialogField(dialog, "_name", TaskName);
                            SetDialogField(dialog, "_localPath", _src);
                            SetDialogField(dialog, "_remotePath", _dst);
                            ((System.Windows.Forms.Button)dialog.AcceptButton!).PerformClick();
                            break;

                        case 2:   // 任务行应已出现且自动勾选；直接点「立即同步」验证无需手动勾选
                            var row = main.TaskList.Items.Cast<System.Windows.Forms.ListViewItem>()
                                .FirstOrDefault(i => i.Text == TaskName);
                            if (row is null) return;
                            autoChecked = row.Checked ? "已勾选" : "未勾选";
                            runnerStarted = orchestrator.Find(TaskName) is not null;
                            timeline.Add($"任务行出现，自动勾选={autoChecked}，runner={runnerStarted}");
                            stage = 3;
                            FindDescendantButton(main, "立即同步")!.PerformClick();
                            break;

                        case 3:   // 等真实落盘
                            if (File.Exists(Path.Combine(_dst, ProbeFile)))
                            {
                                copied = true;
                                timeline.Add($"文件已复制到 {_dst}");
                                pump.Stop();
                                main.Close();
                                owner.Close();
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    timeline.Add($"异常：{ex.Message}");
                    pump.Stop();
                    main.Close();
                    owner.Close();
                }
            };
            pump.Start();
        });

        try
        {
            Assert.Empty(popupsOfLastRun);   // 全程不得出现「请先选中一个任务」等弹窗
            Assert.True(File.Exists(AppPaths.ConfigPath), "新增「确定」后 tasks.json 未落盘");
            Assert.Equal("已勾选", autoChecked);
            Assert.True(runnerStarted, "编排器没有该任务的 runner");
            Assert.True(copied, $"立即同步后文件没有真实复制到 {_dst}。时间线：{string.Join(" | ", timeline)}");
        }
        finally
        {
            // 必须回收：泄漏的 runner 会持续轮询扫描沙盒盘，扰动后续时序敏感测试
            try { orchestrator?.Dispose(); } catch { /* 清理尽力而为 */ }
        }
    }

    /// <summary>v1.9：编辑任务改名 → 状态库与历史目录随新名迁移（基线续用，不重新全量），
    /// 改名后的任务照常实时同步。旧实现改名=基线作废，大树首轮全量重扫重哈希要几十分钟。</summary>
    [Fact]
    public void 全流程_编辑任务改名_基线迁移且续传照常()
    {
        if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);

        const string oldName = "journey-改名-旧";
        const string newName = "journey-改名-新";
        bool synced1 = false, renamed = false, dbMigrated = false, synced2 = false;
        SyncOrchestrator? orchestrator = null;

        RunJourney((owner, popups) =>
        {
            orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir);
            var main = Offscreen(() => new MainForm(orchestrator));
            main.Show(owner);

            var pump = new System.Windows.Forms.Timer { Interval = 120 };
            var sw = Stopwatch.StartNew();
            var stage = 0;
            pump.Tick += (_, _) =>
            {
                try
                {
                    if (sw.Elapsed > TimeSpan.FromSeconds(30))
                        throw new TimeoutException("旅程超时");
                    switch (stage)
                    {
                        case 0:   // 新增任务「旧名」
                            stage = 1;
                            FindDescendantButton(main, "新增")!.PerformClick();
                            stage = 2;
                            break;

                        case 1:   // 模态内：填名与路径 → 确定
                            var addDialog = Application.OpenForms.OfType<TaskEditDialog>().LastOrDefault();
                            if (addDialog is null) return;
                            SetDialogField(addDialog, "_name", oldName);
                            SetDialogField(addDialog, "_localPath", _src);
                            SetDialogField(addDialog, "_remotePath", _dst);
                            ((System.Windows.Forms.Button)addDialog.AcceptButton!).PerformClick();
                            break;

                        case 2:   // 等首轮落位（建立基线）→ 点「编辑」
                            if (!File.Exists(Path.Combine(_dst, ProbeFile))) return;
                            synced1 = true;
                            main.TaskList.Items[0].Selected = true;
                            stage = 3;
                            FindDescendantButton(main, "编辑")!.PerformClick();
                            stage = 4;
                            break;

                        case 3:   // 模态内：改名「新名」→ 确定
                            var editDialog = Application.OpenForms.OfType<TaskEditDialog>().LastOrDefault();
                            if (editDialog is null) return;
                            SetDialogField(editDialog, "_name", newName);
                            ((System.Windows.Forms.Button)editDialog.AcceptButton!).PerformClick();
                            break;

                        case 4:   // 等改名生效 + 状态库迁移完成（后台重载链）
                            var configs = DataSys.Core.Config.TaskConfigStore.Load(AppPaths.ConfigPath);
                            var newDb = Path.Combine(AppPaths.StateDir,
                                $"{SyncOrchestrator.SafeName(newName)}-{SyncOrchestrator.StableDbStamp(newName)}.db");
                            var oldDb = Path.Combine(AppPaths.StateDir,
                                $"{SyncOrchestrator.SafeName(oldName)}-{SyncOrchestrator.StableDbStamp(oldName)}.db");
                            if (!configs.Any(c => c.Name == newName) || orchestrator.Find(newName) is null) return;
                            renamed = true;
                            if (!File.Exists(newDb) || File.Exists(oldDb)) return;
                            dbMigrated = true;
                            stage = 5;
                            break;

                        case 5:   // 改名后写入第二个文件 → 验证续传照常（基线续用）
                            File.WriteAllText(Path.Combine(_src, "journey-改名后续.txt"), "after-rename");
                            stage = 6;
                            break;

                        case 6:
                            if (File.Exists(Path.Combine(_dst, "journey-改名后续.txt")))
                            {
                                synced2 = true;
                                pump.Stop();
                                main.Close();
                                owner.Close();
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    popups.Add($"异常：{ex.Message}");
                    pump.Stop();
                    main.Close();
                    owner.Close();
                }
            };
            pump.Start();
        });

        try
        {
            Assert.True(synced1, "改名前首轮应真实落盘");
            Assert.True(renamed, "改名后配置与编排器应切到新名");
            Assert.True(dbMigrated, "状态库应迁移到新稳定名、旧稳定名不残留");
            Assert.True(synced2, "改名迁移后续传应照常工作");
        }
        finally
        {
            try { orchestrator?.Dispose(); } catch { }
        }
    }

    [Fact]
    public void 全流程_空列表点立即同步_提示指向新增()
    {
        if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);

        var (popups, _) = RunJourney((owner, popups) =>
        {
            var orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir);
            var main = Offscreen(() => new MainForm(orchestrator));
            main.Show(owner);
            var pump = new System.Windows.Forms.Timer { Interval = 120 };
            var clicked = false;
            pump.Tick += (_, _) =>
            {
                if (popups.Count > 0)
                {
                    pump.Stop();
                    main.Close();
                    owner.Close();
                    return;
                }
                if (clicked) return;
                clicked = true;
                FindDescendantButton(main, "立即同步")!.PerformClick();
            };
            pump.Start();
        });

        var popup = Assert.Single(popups);
        Assert.Contains("新增", popup);   // 空列表必须指向「去新增」，而不是让用户莫名其妙
    }

    [Fact]
    public void 全流程_路径未填点勾选内容_被拦截并引导先填路径()
    {
        var (popups, _) = RunJourney((owner, popups) =>
        {
            var edit = Offscreen(() => new TaskEditDialog());   // 路径留空（用户陷阱场景）
            var pickBtn = FindDescendantButton(edit, "勾选要同步的内容…");
            Assert.NotNull(pickBtn);
            edit.Show(owner);   // 必须真实显示（屏幕外）：归属不可见窗体的 MessageBox 会直接返回、不显示

            var pump = new System.Windows.Forms.Timer { Interval = 120 };
            var clicked = false;
            var sw = Stopwatch.StartNew();
            pump.Tick += (_, _) =>
            {
                if (popups.Count > 0)
                {
                    pump.Stop();
                    edit.Close();
                    owner.Close();
                    return;
                }
                if (sw.Elapsed > TimeSpan.FromSeconds(8))
                {
                    popups.Add("提示：超时未见拦截弹窗");
                    pump.Stop();
                    edit.Close();
                    owner.Close();
                    return;
                }
                if (clicked) return;
                clicked = true;   // one-shot：MessageBox 模态期间的 tick 不得重复点击
                pickBtn.PerformClick();
                if (Application.OpenForms.OfType<FolderPickDialog>().Any())
                    popups.Add("提示：回归——空路径仍打开了勾选器");
            };
            pump.Start();
        });

        var popup = Assert.Single(popups);
        Assert.Contains("请先填写", popup);
    }

    [Fact]
    public void 全流程_新增已禁用任务_立即同步提示禁用与编辑指引()
    {
        if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);

        string rowState = "";
        var (popups, _) = RunJourney((owner, popups) =>
        {
            var orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir);
            var main = Offscreen<MainForm>(() => new MainForm(orchestrator));
            main.Show(owner);

            var pump = new System.Windows.Forms.Timer { Interval = 120 };
            var sw = Stopwatch.StartNew();
            var stage = 0;
            pump.Tick += (_, _) =>
            {
                try
                {
                    if (sw.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException("旅程超时");
                    switch (stage)
                    {
                        case 0:
                            stage = 1;
                            FindDescendantButton(main, "新增")!.PerformClick();
                            stage = 2;
                            break;

                        case 1:   // 填路径，但取消「启用任务」勾选
                            var dialog = Application.OpenForms.OfType<TaskEditDialog>().LastOrDefault();
                            if (dialog is null) return;
                            SetDialogField(dialog, "_name", "禁用任务");
                            SetDialogField(dialog, "_localPath", _src);
                            SetDialogField(dialog, "_remotePath", _dst);
                            SetDialogCheck(dialog, "_enabled", isChecked: false);
                            ((System.Windows.Forms.Button)dialog.AcceptButton!).PerformClick();
                            break;

                        case 2:   // 行出现且状态列为已禁用；点立即同步应给出「禁用+编辑」指引
                            var row = main.TaskList.Items.Cast<System.Windows.Forms.ListViewItem>()
                                .FirstOrDefault(i => i.Text == "禁用任务");
                            if (row is null) return;
                            rowState = row.SubItems[4].Text;
                            stage = 3;
                            FindDescendantButton(main, "立即同步")!.PerformClick();
                            break;

                        case 3:   // 等弹窗被捕获
                            if (popups.Count > 0)
                            {
                                pump.Stop();
                                main.Close();
                                owner.Close();
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    popups.Add($"提示：测试异常 {ex.Message}");
                    pump.Stop();
                    main.Close();
                    owner.Close();
                }
            };
            pump.Start();
        });

        Assert.Single(popups);
        Assert.Contains("禁用状态", popups[0]);
        Assert.Contains("编辑", popups[0]);
        Assert.Equal("已禁用", rowState);
    }

    [Fact]
    public void 全流程_两端同名文件内容不同_详情面板出现结构化冲突块()
    {
        if (File.Exists(AppPaths.ConfigPath)) File.Delete(AppPaths.ConfigPath);

        // 预置两端同名不同内容 → 新增任务首轮即触发冲突；本地后写=更新 → 本地胜出
        var localContent = "local-" + DateTime.Now.ToString("yyyyMMddHHmmss");
        File.WriteAllText(Path.Combine(_src, "冲突样例.txt"), localContent);
        File.WriteAllText(Path.Combine(_dst, "冲突样例.txt"), "remote-should-lose");
        File.SetLastWriteTimeUtc(Path.Combine(_src, "冲突样例.txt"), DateTime.UtcNow);
        File.SetLastWriteTimeUtc(Path.Combine(_dst, "冲突样例.txt"), DateTime.UtcNow.AddHours(-2));
        SyncOrchestrator? orchestrator = null;
        try
        {
            var recentLog = "";
            var truncated = "未扫描到冲突表";
            var truncatedMin = "未在最小尺寸下扫描";
            var taskName = "冲突-" + Guid.NewGuid().ToString("N")[..8];   // 唯一任务名：独立状态库，保证首轮确定性冲突
            var (popups, _) = RunJourney((owner, popups) =>
            {
                orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, AppPaths.StateDir);
                var main = Offscreen<MainForm>(() => new MainForm(orchestrator));
                main.Show(owner);

                var pump = new System.Windows.Forms.Timer { Interval = 120 };
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var stage = 0;
                pump.Tick += (_, _) =>
                {
                    try
                    {
                        if (sw.Elapsed > TimeSpan.FromSeconds(40)) throw new TimeoutException("旅程超时");
                        switch (stage)
                        {
                            case 0:
                                stage = 1;
                                FindDescendantButton(main, "新增")!.PerformClick();
                                stage = 2;
                                break;
                            case 1:
                                var dialog = Application.OpenForms.OfType<TaskEditDialog>().LastOrDefault();
                                if (dialog is null) return;
                                SetDialogField(dialog, "_name", taskName);
                                SetDialogField(dialog, "_localPath", _src);
                                SetDialogField(dialog, "_remotePath", _dst);
                                ((System.Windows.Forms.Button)dialog.AcceptButton!).PerformClick();
                                break;
                            case 2:   // 等冲突出现在冲突表里
                                var runner = orchestrator.Find(taskName);
                                if (runner is null) return;
                                var grid = main.ConflictGrid;
                                if (!grid.Visible || grid.Rows.Count == 0) return;

                                recentLog = string.Join("§", grid.Rows.Cast<DataGridViewRow>()
                                    .Select(r => string.Join("|", r.Cells.Cast<DataGridViewCell>()
                                        .Select(c => c.FormattedValue?.ToString()))));
                                // 冲突表各列内容必须完整可见（v1.7.2：「保留版本」「被替换的旧版」此前被省略号截断）
                                truncated = string.Join("；", LayoutOverlapScanner.ScanTruncations(main)
                                    .Select(t => $"{t.Control}：「{t.Text}」需 {t.NeededPx}px / 有 {t.HavePx}px"));
                                if (TestBootstrap.ScreenshotPath("journey-conflict-grid.png") is { } shot)
                                    main.CaptureScreenshot(shot);

                                // 同一画面缩到最小窗口尺寸再查一遍、再留一张图（UI 红线要求含最小尺寸目检）
                                main.Size = main.MinimumSize;
                                Application.DoEvents();
                                truncatedMin = string.Join("；", LayoutOverlapScanner.ScanTruncations(main)
                                    .Select(t => $"{t.Control}：「{t.Text}」需 {t.NeededPx}px / 有 {t.HavePx}px"));
                                if (TestBootstrap.ScreenshotPath("journey-conflict-grid-min.png") is { } minShot)
                                    main.CaptureScreenshot(minShot);
                                pump.Stop();
                                main.Close();
                                owner.Close();
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        recentLog = "异常：" + ex.Message;
                        pump.Stop();
                        main.Close();
                        owner.Close();
                    }
                };
                pump.Start();
            });

            Assert.Empty(popups);
            Assert.Contains("冲突样例.txt", recentLog);
            Assert.Contains("两端各自修改过", recentLog);
            Assert.Contains("保留本地的版本", recentLog);    // 保留版本列
            Assert.Contains("conflict-", recentLog);
            Assert.Contains("两端已一致", recentLog);
            Assert.Contains(localContent, File.ReadAllText(Path.Combine(_dst, "冲突样例.txt")));   // 保留版本落位
            Assert.True(truncated == "", "界面有文字被截断：" + truncated);
            Assert.True(truncatedMin == "", "最小窗口尺寸下界面有文字被截断：" + truncatedMin);
        }
        finally
        {
            // 必须回收：泄漏的 runner 会持续扫描/哈希沙盒文件，与其他用例写文件相撞（IOException 抖动根因），
            // 也会占着文件让 Dispose 删不掉用例的独占子目录
            try { orchestrator?.Dispose(); } catch { }
        }
    }

    // ---------- 离屏旅程驱动 ----------

    private static List<string> popupsOfLastRun = [];

    /// <summary>屏幕外宿主 + Application.Run 真实消息泵；期间弹出的「提示/校验」MessageBox 会被记录并自动关闭。</summary>
    private static (List<string> popups, List<string> timeline) RunJourney(
        Action<Form, List<string>> wire)
    {
        var popups = new List<string>();
        var timeline = new List<string>();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var owner = new Form
                {
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(-20000, -20000),
                    Text = "datasync-e2e",
                };
                var closer = new System.Windows.Forms.Timer { Interval = 120 };
                closer.Tick += (_, _) =>
                {
                    // 只枚举本线程的窗口：绝不能碰桌面上其他程序的对话框（FindWindow 是全局搜索，会误伤）
                    var tid = GetCurrentThreadId();
                    EnumThreadWindows(tid, (hwnd, _) =>
                    {
                        var cls = new StringBuilder(64);
                        GetClassName(hwnd, cls, cls.Capacity);
                        if (cls.ToString() != "#32770") return true;
                        var title = new StringBuilder(128);
                        GetWindowText(hwnd, title, title.Capacity);
                        var titleText = title.ToString();
                        if (titleText is not ("提示" or "校验")) return true;
                        var body = new StringBuilder(1024);
                        GetMessageBoxBody(hwnd, body);
                        popups.Add($"{titleText}：{body}");
                        PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        return true;
                    }, IntPtr.Zero);
                };
                closer.Start();
                owner.Shown += (_, _) => wire(owner, popups);
                Application.Run(owner);
                closer.Stop();
                closer.Dispose();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(40));
        popupsOfLastRun = popups;
        if (!thread.IsAlive && failure is not null) throw failure;
        if (thread.IsAlive) throw new TimeoutException("旅程线程未在时限内结束");
        return (popups, timeline);
    }

    private static T Offscreen<T>(Func<T> create) where T : Form
    {
        var form = create();
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-20000, -20000);
        return form;
    }

    private static void SetDialogField(Form dialog, string fieldName, string value)
    {
        var field = typeof(TaskEditDialog).GetField(fieldName,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        ((System.Windows.Forms.TextBox)field!.GetValue(dialog)!).Text = value;
    }

    private static void SetDialogCheck(Form dialog, string fieldName, bool isChecked)
    {
        var field = typeof(TaskEditDialog).GetField(fieldName,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        ((System.Windows.Forms.CheckBox)field!.GetValue(dialog)!).Checked = isChecked;
    }

    private static System.Windows.Forms.Button? FindDescendantButton(Control root, string text)
        => Descendants(root).OfType<System.Windows.Forms.Button>().FirstOrDefault(b => b.Text == text);

    private static IEnumerable<Control> Descendants(Control c)
        => c.Controls.OfType<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));

    // ---------- Win32：识别并关闭本线程的原生 MessageBox ----------

    private const uint WM_CLOSE = 0x0010;

    private delegate bool EnumThreadWindowsProc(IntPtr hwnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint threadId, EnumThreadWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, IntPtr windowName);

    /// <summary>读取 MessageBox 正文（最长的 Static 子控件文本）。</summary>
    private static void GetMessageBoxBody(IntPtr hwnd, StringBuilder body)
    {
        var after = IntPtr.Zero;
        var best = new StringBuilder(1024);
        while (true)
        {
            after = FindWindowEx(hwnd, after, "Static", IntPtr.Zero);
            if (after == IntPtr.Zero) break;
            var text = new StringBuilder(1024);
            GetWindowText(after, text, text.Capacity);
            if (text.Length > best.Length) best = text;
        }
        body.Append(best);
    }
}
