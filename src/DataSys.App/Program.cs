using System.Text.Json;
using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;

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
    /// 门禁不往里写任何东西（设置了 DATASYS_HOME 就既不读真实配置、也不触发便携迁移）。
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

        (string Name, Form Form)[] forms =
        {
            ("MainForm", main),
            ("TaskEditDialog", edit),
            ("LogForm", log),
            ("FolderPickDialog", pick),
            ("YearRangeDialog", year),
            ("SyncResultForm", result),
            ("HistoryForm", history),
        };

        var report = new Dictionary<string, object>();
        var totalOverlaps = 0;
        var totalTruncations = 0;
        var totalSizeOverflows = 0;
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

            // v1.8.1：默认与最小尺寸都做三项扫描——旧实现最小尺寸只截图不自动扫描，
            // 只在用户把窗口缩到最小时出现的截断/溢出门禁看不见
            form.PerformLayout();
            var (ov1, tr1) = ScanAndCollect(name, form, "默认", sizeIssues, report);
            Shot(form, Path.Combine(outDir, $"{name}.png"));          // 常规尺寸
            form.Size = form.MinimumSize;
            form.PerformLayout();
            var (ov2, tr2) = ScanAndCollect(name, form, "最小", [], report);
            Shot(form, Path.Combine(outDir, $"{name}-min.png"));      // 最小尺寸（红线要求目检）

            totalOverlaps += ov1 + ov2;
            totalTruncations += tr1 + tr2;
        }

        report["layout_overlap_count"] = totalOverlaps;
        report["text_truncation_count"] = totalTruncations;
        report["size_overflow_count"] = totalSizeOverflows;
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        File.WriteAllText(Path.Combine(outDir, "layout-report.json"), json);
        return totalOverlaps == 0 && totalTruncations == 0 && totalSizeOverflows == 0 ? 0 : 1;
    }

    /// <summary>对一个窗体尺寸跑重叠/截断扫描，问题明细（带尺寸标签）累计进报告；返回计数。</summary>
    static (int Overlaps, int Truncations) ScanAndCollect(string name, Form form, string sizeTag,
        List<string> extraIssues, Dictionary<string, object> report)
    {
        var issues = new List<string>(extraIssues);
        var overlaps = LayoutOverlapScanner.Scan(form);
        var truncations = LayoutOverlapScanner.ScanTruncations(form);
        issues.AddRange(overlaps.Select(o =>
            $"{sizeTag}重叠 {o.Container}: [{o.ControlA}] × [{o.ControlB}] @ {o.Intersection}"));
        issues.AddRange(truncations.Select(t =>
            $"{sizeTag}截断 {t.Container}: [{t.Control}] 文字放不下（需 {t.NeededPx}px / 有 {t.HavePx}px）「{t.Text}」"));
        if (issues.Count > 0)
            report[name] = report.TryGetValue(name, out var existing) && existing is string s && s != "OK"
                ? s + " | " + string.Join(" | ", issues)
                : string.Join(" | ", issues);
        else if (!report.ContainsKey(name))
            report[name] = "OK";
        return (overlaps.Count, truncations.Count);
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
