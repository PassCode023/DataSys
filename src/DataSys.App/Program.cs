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
            var code = RunLayoutGate(args);
            Console.Out.Flush();
            Environment.Exit(code);   // 强制退出：离屏窗体可能残留消息循环，阻塞进程会锁死 exe 影响重发布
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
        return 0;
    }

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

        using var main = new MainForm();
        using var edit = new TaskEditDialog();
        using var log = new LogForm();
        using var pick = new FolderPickDialog();
        using var year = new YearRangeDialog();
        using var result = new SyncResultForm();

        (string Name, Form Form)[] forms =
        {
            ("MainForm", main),
            ("TaskEditDialog", edit),
            ("LogForm", log),
            ("FolderPickDialog", pick),
            ("YearRangeDialog", year),
            ("SyncResultForm", result),
        };

        var report = new Dictionary<string, object>();
        var totalOverlaps = 0;
        foreach (var (name, form) in forms)
        {
            form.PerformLayout();
            var overlaps = LayoutOverlapScanner.Scan(form);
            totalOverlaps += overlaps.Count;

            Shot(form, Path.Combine(outDir, $"{name}.png"));          // 常规尺寸
            form.Size = form.MinimumSize;
            form.PerformLayout();
            Shot(form, Path.Combine(outDir, $"{name}-min.png"));      // 最小尺寸（红线要求目检）

            report[name] = overlaps.Count == 0
                ? "OK"
                : string.Join(" | ", overlaps.Select(o =>
                    $"{o.Container}: [{o.ControlA}] × [{o.ControlB}] @ {o.Intersection}"));
        }

        report["layout_overlap_count"] = totalOverlaps;
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        File.WriteAllText(Path.Combine(outDir, "layout-report.json"), json);
        return totalOverlaps == 0 ? 0 : 1;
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
