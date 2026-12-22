using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// 同步结果明细窗口：真实失败数据（占用文件）下，任务结果网格与失败明细网格正确呈现
/// （同步了多少/失败了多少/为什么失败/失败后的处理方式），并截图留档供交付前自检。
/// </summary>
[Collection("ui-serial")]
public class SyncResultFormTests : IDisposable
{
    private readonly string _l = Mk("l");
    private readonly string _r = Mk("r");
    private readonly string _stateDir = Mk("state");
    private readonly string _configPath = Path.Combine(Path.GetTempPath(), $"datasync-result-{Guid.NewGuid():N}.json");

    private static string Mk(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-result-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(_l, true); } catch { }
        try { Directory.Delete(_r, true); } catch { }
        try { Directory.Delete(_stateDir, true); } catch { }
        try { File.Delete(_configPath); } catch { }
    }

    [Fact]
    public void 结果明细_任务计数与失败明细正确_截图留档()
    {
        LayoutGateTests.StaRun(() =>
        {
            File.WriteAllText(Path.Combine(_l, "locked.txt"), "data");

            // 先独占占用，再启动——首轮必然失败（确定性）
            FileStream? lockStream = null;
            for (var attempt = 0; lockStream is null; attempt++)
            {
                try
                {
                    lockStream = new FileStream(Path.Combine(_l, "locked.txt"),
                        FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(200);
                }
            }
            using (lockStream)
            {
                TaskConfigStore.Save(_configPath,
                    [new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { PollIntervalSec = 3600 }]);
                using var orchestrator = new SyncOrchestrator(_configPath, _stateDir);
                orchestrator.StartAll();

                using var owner = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000) };
                owner.Show();
                using var form = DesignSize.Form(new SyncResultForm(orchestrator));
                form.Show(owner);

                Assert.True(WaitUntil(() => form.FailGrid.Rows.Count >= 1, "失败明细应出现被占用文件"));
                Assert.True(WaitUntil(() =>
                    long.TryParse(form.TaskGrid.Rows[0].Cells["failed"].FormattedValue?.ToString(), out var n) && n >= 1,
                    "任务结果网格累计失败应 ≥1"));   // 累计计数（long 字段，重试轮会继续累加，只断言下限）
                var failText = string.Join("|", form.FailGrid.Rows[0].Cells.Cast<DataGridViewCell>()
                    .Select(c => c.FormattedValue?.ToString()));
                Assert.Contains("locked.txt", failText);
                Assert.Contains("重试", failText);   // 处理方式可见

                // 最近同步文件表：失败的动作也要出现（动作=直白描述，结果=失败）
                Assert.True(form.FileGrid.Rows.Count >= 1, "最近同步文件表应有记录");
                var fileText = string.Join("|", form.FileGrid.Rows[0].Cells.Cast<DataGridViewCell>()
                    .Select(c => c.FormattedValue?.ToString()));
                Assert.Contains("复制（本地→远程，未完成）", fileText);   // 动作列写明尝试与结果
                Assert.Contains("失败", fileText);

                // 三张表的单元格内容必须完整可见（v1.7.2：「处理方式」等长文本此前被省略号截断）
                var truncated = LayoutOverlapScanner.ScanTruncations(form)
                    .Select(t => $"{t.Control}：「{t.Text}」需 {t.NeededPx}px / 有 {t.HavePx}px");
                Assert.Empty(truncated);

                if (TestBootstrap.ScreenshotPath("result-form.png") is { } shot)
                    form.CaptureScreenshot(shot);
            }
        });
    }

    /// <summary>网格单元格只在空格与汉字之间折行：放不进列宽的路径长串必须被插入折行点（内容一字不少），
    /// 每个折不动的片段都放得进列宽；短文本原样。宽度按实际渲染度量，不凭估算。</summary>
    [Fact]
    public void 网格文本_放不进列宽的长串按宽度插入折行点_短文本原样()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var font = new Font("微软雅黑", 9F);
            const int width = 330;
            const string path = @"C:\Users\CodeCityBlack\AppData\Local\Temp\datasync-ui-scan-bf4fae747cd0466cbb3253ea6799358c\r\locked";
            var shown = GridText.BreakLongRuns("原因：" + path, width, font);

            Assert.StartsWith(@"原因：C:\ ", shown);                     // 优先在路径分隔符后面折
            Assert.Equal("原因：" + path, shown.Replace(" ", ""));       // 内容一字不少
            Assert.Contains("datasync-ui-scan-", shown);                 // 超长文件名被硬折，而不是被切掉
            foreach (var run in GridText.UnbreakableRuns(shown))
                Assert.True(TextRenderer.MeasureText(run, font, new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= width,
                    $"「{run}」放不进 {width}px 的列宽");

            Assert.Equal("短文本 原样", GridText.BreakLongRuns("短文本 原样", width, font));
            Assert.Equal(path, GridText.BreakLongRuns(path, 100000, font));   // 列够宽：不动
            Assert.Equal("", GridText.BreakLongRuns("", width, font));
            Assert.Equal("", GridText.BreakLongRuns(null, width, font));
        });
    }

    /// <summary>v1.7.5：扫描时读不出来的目录也要进失败明细——哪一端、哪个目录、为什么、怎么处理的
    /// （旧实现一个目录读不出来就整轮作废，明细里只有一条「通道异常」，其余文件一个都同步不了）。</summary>
    [Fact]
    public void 结果明细_读不出来的目录进失败明细_截图留档()
    {
        LayoutGateTests.StaRun(() =>
        {
            Directory.CreateDirectory(Path.Combine(_l, "locked"));
            Directory.CreateDirectory(Path.Combine(_r, "locked"));
            File.WriteAllText(Path.Combine(_l, "locked", "x.txt"), "x");
            TaskConfigStore.Save(_configPath,
                [new SyncTaskConfig("t", SyncMode.ToRemote, _l, _r) { PollIntervalSec = 3600 }]);
            using var orchestrator = new SyncOrchestrator(_configPath, _stateDir);
            using var deny = AclDeny.List(Path.Combine(_r, "locked"));
            orchestrator.StartAll();

            using var owner = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000) };
            owner.Show();
            using var form = DesignSize.Form(new SyncResultForm(orchestrator));
            form.Show(owner);

            Assert.True(WaitUntil(() => form.FailGrid.Rows.Count >= 1, "失败明细应出现读不出来的目录"));
            var failText = string.Join("|", form.FailGrid.Rows[0].Cells.Cast<DataGridViewCell>()
                .Select(c => c.FormattedValue?.ToString()));
            Assert.Contains("远程", failText);   // 哪一端
            Assert.Contains("locked", failText); // 哪个目录
            Assert.Contains("没有访问权限", failText);
            Assert.Contains("跳过", failText);   // 处理方式：已跳过，其余照常

            // 原因里带完整路径——没有空格的长串，网格单元格不会在长串中间折行，会被列边缘切掉
            // （v1.7.5 截图复核发现；布局门禁的截断扫描也量不出来）。显示文本必须被插入了折行点，
            // 且每个「折不动」的片段都放得进列宽（按实际渲染宽度量，不凭估算）
            var reason = orchestrator.Tasks[0].Status.Live!.ScanErrors![0].Reason;
            var shown = form.FailGrid.Rows[0].Cells["reason"].FormattedValue!.ToString()!;
            Assert.NotEqual(reason, shown);
            Assert.True(shown.Replace(" ", "") == reason, "插入折行点不得改动内容本身");
            var columnWidth = form.FailGrid.Columns["reason"].Width;
            foreach (var run in GridText.UnbreakableRuns(shown))
                Assert.True(TextRenderer.MeasureText(run, form.FailGrid.Font, new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= columnWidth,
                    $"「{run}」仍放不进 {columnWidth}px 的原因列，会被切掉");

            var truncated = LayoutOverlapScanner.ScanTruncations(form)
                .Select(t => $"{t.Control}：「{t.Text}」需 {t.NeededPx}px / 有 {t.HavePx}px");
            Assert.Empty(truncated);

            if (TestBootstrap.ScreenshotPath("result-form-scan-error.png") is { } shot)
                form.CaptureScreenshot(shot);
        });
    }

    [Fact]
    public void 界面自检_勾选恢复与上轮同步摘要展示()
    {
        LayoutGateTests.StaRun(() =>
        {
            // 生产语义：tasks.json 与 ui-state 先于窗口存在（模拟重启前的最后状态）
            var configs = new List<SyncTaskConfig> { new("t", SyncMode.ToRemote, _l, _r) { PollIntervalSec = 3600 } };
            TaskConfigStore.Save(AppPaths.ConfigPath, configs);
            File.WriteAllText(Path.Combine(_l, "done.txt"), "done");
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(Path.Combine(AppPaths.Root, "ui-state.json"),
                System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string[]> { ["checked"] = ["t"] }));

            using var orchestrator = new SyncOrchestrator(AppPaths.ConfigPath, _stateDir);
            orchestrator.StartAll();

            using var main = DesignSize.Form(new MainForm(orchestrator));
            main.StartPosition = FormStartPosition.Manual;
            main.Location = new Point(-20000, -20000);
            main.Show();   // 离屏显示一帧：布局/绘制/勾选恢复全部生效
            Application.DoEvents();

            Assert.True(WaitUntil(() => main.TaskList.Items.Count > 0 && main.TaskList.Items[0].Checked,
                "ui-state 勾选应恢复"), "勾选恢复");
            Assert.True(WaitUntil(() => main.DetailHeaderText.Contains("上轮同步"), "应显示上轮同步摘要"), "上轮摘要");

            if (TestBootstrap.ScreenshotPath("main-idle-summary.png") is { } shot)
                main.CaptureScreenshot(shot);
        });
    }


    private static bool WaitUntil(Func<bool> condition, string failMessage)
    {
        var deadline = Environment.TickCount64 + 12000;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Application.DoEvents();   // v2.0.2：界面测试等在 STA 线程，必须泵消息让窗体定时刷新跑起来（CI 慢机首次暴露）
            Thread.Sleep(100);
        }
        Assert.Fail(failMessage);
        return false;
    }

    [Fact]
    public void 结果明细窗_隐藏期间停表_显示时恢复()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var form = DesignSize.Form(new SyncResultForm());
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-20000, -20000);   // 离屏显示，不打扰桌面
            Assert.False(form.RefreshTimerEnabled, "隐藏时计时器应停止（旧实现关到后台仍每秒重绑三张网格）");
            form.Visible = true;
            Assert.True(form.RefreshTimerEnabled, "显示时计时器应恢复");
            form.Visible = false;
            Assert.False(form.RefreshTimerEnabled);
        });
    }
}
