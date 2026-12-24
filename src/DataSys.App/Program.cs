using System.Text.Json;
using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Model;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--verify-layout"))
        {
            UseThrowawayDataRoot();   // 必须先于任何窗体构造：AppPaths 一初始化就可能执行便携迁移
            var code = RunLayoutGate(args);
            Console.Out.Flush();
            Environment.Exit(code);   // 强制退出：离屏窗体可能残留消息循环，阻塞进程会锁死 exe 影响重发布
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
        return 0;
    }

    /// <summary>
    /// 诊断模式（--verify-layout）只做离屏渲染：把数据根指向 %TEMP% 下一个固定的目录名，
    /// 门禁不往里写任务数据（设置了 DATASYS_HOME 就既不读真实配置、也不触发便携迁移）；
    /// 仅往这个一次性目录里放一条假历史记录（历史窗体还原条场景用）。
    /// 必须在任何 AppPaths 访问之前调用：v1.7.1 的门禁进程曾因不带沙盒变量运行 bin\Debug 下的 exe，
    /// 把用户真实 %APPDATA% 配置「首次便携迁移」进了编译输出目录。
    /// </summary>
    internal static void UseThrowawayDataRoot()
        => Environment.SetEnvironmentVariable("DATASYS_HOME", Path.Combine(Path.GetTempPath(), "datasync-layout-gate"));

    /// <summary>
    /// UI 交付红线门禁：离屏渲染每个窗体（常规尺寸 + 最小尺寸）截图留档，
    /// 扫描同容器可见控件矩形相交，输出 layout_overlap_count，非 0 返回非零退出码。
    /// 用法：DataSys.App.exe --verify-layout &lt;截图输出目录&gt;
    /// </summary>
    static int RunLayoutGate(string[] args)
    {
        try
        {
            return RunLayoutGateCore(args);
        }
        finally
        {
            // 离屏显示过的窗体可能残留消息循环，强制清线程保证进程退出（否则 exe 被锁无法重发布）
            Application.ExitThread();
        }
    }

    static int RunLayoutGateCore(string[] args)
    {
        var outDir = args.Length > 1 ? args[1] : "screenshots";
        Directory.CreateDirectory(outDir);

        // 小屏红线（v1.7.4）：默认与最小尺寸都必须放进 1080p@150% 的逻辑工作区（1280x688）——
        // 旧主窗体 960x840/最小 760x700、编辑对话框 690 高，在 1366x768@100%（工作区高 728）
        // 与 1080p@150%（折算高 688）两类常见环境下窗体放不下、底部按钮被挤出屏幕
        const int MaxFitWidth = 1280, MaxFitHeight = 688;

        using var main = new MainForm();
        using var edit = new TaskEditDialog();
        using var log = new LogForm();
        using var pick = new FolderPickDialog();
        using var year = new YearRangeDialog();
        using var result = new SyncResultForm();
        using var history = new HistoryForm();
        using var uiError = new UiError("示例错误：保存失败", "文件正被其他程序占用", "关闭占用程序后重试", "E-0001",
            "编号：E-0001\n标题：示例错误\n（门禁样例详情）");

        // 门禁按「设计尺寸」渲染：默认与最小尺寸（能否放进常见小屏另由 size_overflow_count 对照
        // 1280×688 预算检查）。Windows 默认把窗口大小限制在屏幕的最大跟踪尺寸内——显示器休眠、
        // 远程会话断开时系统可能回落到 640×480，那时窗体到不了设计尺寸，门禁量到的是被系统压扁的窗体
        //（v2.0.1 打包前实测：屏幕回落到 640×480 后主窗体 960×680 被压到 660×477，四计数全部失真）。
        // 放开最大尺寸只解除这一项限制，不参与布局；当前屏幕尺寸写进报告备查
        const int GateMax = 5000;
        foreach (var form in new Form[] { main, edit, log, pick, year, result, history, uiError })
            form.MaximumSize = new Size(GateMax, GateMax);
        var screen = Screen.PrimaryScreen.Bounds;
        var mainDefaultSize = main.Size;   // 默认尺寸（下面的循环会把窗体停在最小尺寸，带数据场景要先缩放）
        var editDefaultSize = edit.Size;

        (string Name, Form Form)[] forms =
        {
            ("MainForm", main),
            ("TaskEditDialog", edit),
            ("LogForm", log),
            ("FolderPickDialog", pick),
            ("YearRangeDialog", year),
            ("SyncResultForm", result),
            ("HistoryForm", history),
            ("UiError", uiError),
        };

        var report = new Dictionary<string, object>();
        var totalOverlaps = 0;
        var totalTruncations = 0;
        var totalSizeOverflows = 0;
        var totalControlOverflows = 0;
        foreach (var (name, form) in forms)
        {
            // 小屏红线：默认尺寸必须放进预算工作区（最小尺寸红线由 MinimumSize 属性检查）
            var sizeIssues = new List<string>();
            if (form.Size.Width > MaxFitWidth || form.Size.Height > MaxFitHeight)
                sizeIssues.Add($"默认尺寸 {form.Size.Width}x{form.Size.Height} 超出小屏预算 {MaxFitWidth}x{MaxFitHeight}");
            var min = form.MinimumSize;
            if (min.Width > MaxFitWidth || min.Height > MaxFitHeight)
                sizeIssues.Add($"最小尺寸 {min.Width}x{min.Height} 超出小屏预算 {MaxFitWidth}x{MaxFitHeight}");
            totalSizeOverflows += sizeIssues.Count;

            // v1.8.1：默认与最小尺寸都做扫描——旧实现最小尺寸只截图不自动扫描，
            // 只在用户把窗口缩到最小时出现的截断/溢出门禁看不见
            form.PerformLayout();
            var (ov1, tr1, of1) = ScanAndCollect(name, form, "默认", sizeIssues, report);
            Shot(form, Path.Combine(outDir, $"{name}.png"));          // 常规尺寸
            form.Size = form.MinimumSize;
            form.PerformLayout();
            var (ov2, tr2, of2) = ScanAndCollect(name, form, "最小", [], report);
            Shot(form, Path.Combine(outDir, $"{name}-min.png"));      // 最小尺寸（红线要求目检）

            totalOverlaps += ov1 + ov2;
            totalTruncations += tr1 + tr2;
            totalControlOverflows += of1 + of2;

            // v2.1 B2：任务编辑对话框拆「基本/高级」页签——高级页同样要过四计数门禁并留档截图
            if (form is TaskEditDialog editDialog && editDialog.Tabs.TabCount > 1)
            {
                editDialog.Tabs.SelectedIndex = 1;
                form.Size = editDefaultSize;
                form.PerformLayout();
                var (ovA, trA, ofA) = ScanAndCollect("TaskEditDialog(高级)", form, "默认", [], report);
                Shot(form, Path.Combine(outDir, "TaskEditDialog-advanced.png"));
                form.Size = form.MinimumSize;
                form.PerformLayout();
                var (ovA2, trA2, ofA2) = ScanAndCollect("TaskEditDialog(高级)", form, "最小", [], report);
                Shot(form, Path.Combine(outDir, "TaskEditDialog-advanced-min.png"));
                totalOverlaps += ovA + ovA2;
                totalTruncations += trA + trA2;
                totalControlOverflows += ofA + ofA2;
                editDialog.Tabs.SelectedIndex = 0;
            }
        }

        // 带数据稳态场景（v2.0.0 S5-a；v1.9.1 验收教训：滚动条/长内容问题只在
        // 「带任务数据 + 缩到最小尺寸 + 消息泵稳定」的画面里暴露，空窗体截图看不见）。
        // 全程窗体可见（离屏定位）：隐藏窗体的缩放不会同步触发原生控件的滚动条重算，复现不出缩放期问题
        main.RefreshRows(
        [
            new SyncTaskConfig("样例任务A", SyncMode.Bidirectional, @"C:\数据A", @"C:\数据B"),
            new SyncTaskConfig("样例任务B", SyncMode.ToRemote, @"C:\数据C", @"C:\数据D"),
        ]);
        main.StartPosition = FormStartPosition.Manual;
        main.Location = new Point(-20000, -20000);
        main.Size = mainDefaultSize;
        main.Visible = true;
        Application.DoEvents();
        main.Size = main.MinimumSize;
        Application.DoEvents();
        // 缩放后立即检查残留滚动条（先于稳态泵）：原生 ListView 按旧列宽弹出的横向滚动条
        // 会被 1 秒定时刷新顺手清掉——泵完再查就永远查不到（变异验证实锤）
        var dataList = main.TaskList;
        var dataSum = dataList.Columns.Cast<ColumnHeader>().Sum(c => c.Width);
        var hscrollNow = LayoutOverlapScanner.HasHorizontalScrollBar(dataList);
        if (dataSum > dataList.ClientSize.Width || hscrollNow)
        {
            var issue = $"缩到最小尺寸后列宽合计 {dataSum}px / 客户宽 {dataList.ClientSize.Width}px，"
                        + (hscrollNow ? "残留横向滚动条" : "列溢出");
            report["MainForm(data-min)"] = issue;
            totalControlOverflows++;
        }
        var steadyUntil = DateTime.UtcNow.AddSeconds(1.2);
        while (DateTime.UtcNow < steadyUntil) { Application.DoEvents(); Thread.Sleep(30); }
        var dataIssues = new List<string>();
        var (ovD, trD, ofD) = ScanAndCollect("MainForm(data-min)", main, "最小", dataIssues, report);
        totalOverlaps += ovD;
        totalTruncations += trD;
        totalControlOverflows += ofD;
        using (var bitmap = new Bitmap(main.Width, main.Height))
        {
            main.DrawToBitmap(bitmap, new Rectangle(0, 0, main.Width, main.Height));
            bitmap.Save(Path.Combine(outDir, "MainForm-data-min.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        main.Visible = false;

        // v2.2.0：「更多 ▾」弹出菜单不在窗体布局门禁扫描范围内（ContextMenuStrip 是顶层窗口，
        // 不是窗体子控件）——单独展开并截图留档，交付前人工目检菜单项文字是否完整
        main.Size = mainDefaultSize;
        main.PerformLayout();
        main.Visible = true;
        main.MoreMenu.Show(main.MoreButton, new Point(0, main.MoreButton.Height));
        Application.DoEvents();
        using (var menuBitmap = new Bitmap(main.MoreMenu.Width, main.MoreMenu.Height))
        {
            main.MoreMenu.DrawToBitmap(menuBitmap, new Rectangle(0, 0, main.MoreMenu.Width, main.MoreMenu.Height));
            menuBitmap.Save(Path.Combine(outDir, "MainForm-more-menu.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        main.MoreMenu.Close();
        main.Visible = false;

        // 带还原入口的历史窗体（v2.0.1）：上面那架是不带触发入口的空窗体——还原条整行隐藏，
        // v2.0.0 S2-c 新增的这一行从来没被门禁扫描/截图过。这里预填一条历史记录并选中它，
        // 让版本列表与按钮的启用态也进画面；先显示一帧（Load 读历史库，与真实打开一致）再扫描
        var gateHistoryRoot = Path.Combine(Path.GetTempPath(), "datasync-layout-gate", "history");
        var gateTaskDir = Path.Combine(gateHistoryRoot, "样例任务A");
        Directory.CreateDirectory(gateTaskDir);
        File.WriteAllBytes(Path.Combine(gateTaskDir, "年度汇总表.20261217-080000-000.xlsx"), "gate-sample"u8.ToArray());
        using var historyRestore = new HistoryForm("样例任务A", gateHistoryRoot, @"C:\数据A", @"C:\数据B",
            restoreTrigger: (_, _) => true, restoreVersionTrigger: _ => true);
        historyRestore.MaximumSize = new Size(GateMax, GateMax);
        historyRestore.StartPosition = FormStartPosition.Manual;
        historyRestore.Location = new Point(-20000, -20000);
        historyRestore.Visible = true;
        Application.DoEvents();
        historyRestore.SelectFile(0);
        historyRestore.VersionList.Items[0].Selected = true;   // 再选中版本：三个按钮的启用态进画面
        historyRestore.Visible = false;
        (string SizeTag, string Shot)[] restoreShots = [("默认", "HistoryForm-restore.png"), ("最小", "HistoryForm-restore-min.png")];
        foreach (var (sizeTag, shot) in restoreShots)
        {
            historyRestore.PerformLayout();
            var (ovR, trR, ofR) = ScanAndCollect("HistoryForm(restore)", historyRestore, sizeTag, [], report);
            totalOverlaps += ovR;
            totalTruncations += trR;
            totalControlOverflows += ofR;
            Shot(historyRestore, Path.Combine(outDir, shot));
            historyRestore.Size = historyRestore.MinimumSize;
        }

        report["screen"] = $"{screen.Width}x{screen.Height}";   // 门禁在什么屏幕下渲染（窗体本身按设计尺寸，不受屏幕限制）
        report["layout_overlap_count"] = totalOverlaps;
        report["text_truncation_count"] = totalTruncations;
        report["size_overflow_count"] = totalSizeOverflows;
        report["control_overflow_count"] = totalControlOverflows;
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        File.WriteAllText(Path.Combine(outDir, "layout-report.json"), json);
        return totalOverlaps == 0 && totalTruncations == 0 && totalSizeOverflows == 0 && totalControlOverflows == 0 ? 0 : 1;
    }

    /// <summary>对一个窗体尺寸跑重叠/截断/溢出扫描，问题明细（带尺寸标签）累计进报告；返回计数。</summary>
    static (int Overlaps, int Truncations, int Overflows) ScanAndCollect(string name, Form form, string sizeTag,
        List<string> extraIssues, Dictionary<string, object> report)
    {
        var issues = new List<string>(extraIssues);
        var overlaps = LayoutOverlapScanner.Scan(form);
        var truncations = LayoutOverlapScanner.ScanTruncations(form);
        var overflows = LayoutOverlapScanner.ScanOverflows(form);
        issues.AddRange(overlaps.Select(o =>
            $"{sizeTag}重叠 {o.Container}: [{o.ControlA}] × [{o.ControlB}] @ {o.Intersection}"));
        issues.AddRange(truncations.Select(t =>
            $"{sizeTag}截断 {t.Container}: [{t.Control}] 文字放不下（需 {t.NeededPx}px / 有 {t.HavePx}px）「{t.Text}」"));
        issues.AddRange(overflows.Select(o =>
            $"{sizeTag}溢出 {o.Container}: [{o.Control}] {o.ChildBounds} 越出父容器 {o.ParentBounds}"));
        if (issues.Count > 0)
            report[name] = report.TryGetValue(name, out var existing) && existing is string s && s != "OK"
                ? s + " | " + string.Join(" | ", issues)
                : string.Join(" | ", issues);
        else if (!report.ContainsKey(name))
            report[name] = "OK";
        return (overlaps.Count, truncations.Count, overflows.Count);
    }

    static void Shot(Form form, string path)
    {
        // 离屏真实显示一帧：创建全部子控件句柄并完成实际布局，DrawToBitmap 才能画出子控件
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-20000, -20000);
        form.Visible = true;
        Application.DoEvents();
        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(0, 0, form.Width, form.Height));
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        form.Visible = false;
    }
}
