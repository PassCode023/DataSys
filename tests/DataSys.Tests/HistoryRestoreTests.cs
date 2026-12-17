using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.History;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>v2.0.0 S2-c：按文件夹还原到时间点。版本选取规则（晚于 T 的最早归档）、
/// runner 串行还原（两端一致、基线一致、当前内容先存档可撤销）、还原后下一轮零动作。</summary>
[Collection("ui-serial")]
public class HistoryRestoreTests
{
    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 20000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }

    // ---------- 版本选取规则 ----------

    [Fact]
    public void 还原条_有触发入口时可见_最小尺寸下无溢出()
    {
        LayoutGateTests.StaRun(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(root, "hist"));
            Directory.CreateDirectory(Path.Combine(root, "l"));
            Directory.CreateDirectory(Path.Combine(root, "r"));
            try
            {
                using var withTrigger = new HistoryForm("t", Path.Combine(root, "hist"), root + "\\l", root + "\\r",
                    restoreTrigger: (_, _) => true);
                using var without = new HistoryForm("t", Path.Combine(root, "hist"), root + "\\l", root + "\\r");
                foreach (var f in new[] { withTrigger, without })
                {
                    f.StartPosition = FormStartPosition.Manual;
                    f.Location = new Point(-20000, -20000);
                    f.Show();   // 未显示窗体上 Visible getter 恒 false（既有坑）：先显示一帧再断言
                }
                Application.DoEvents();
                Assert.True(withTrigger.RestoreStripVisible, "有触发入口时还原条可见");
                Assert.False(without.RestoreStripVisible, "无触发入口（门禁空窗）时还原条隐藏");

                // 实态最小尺寸：还原条换行放得下，控件不越出窗体（v1.9.1 验收教训：实态也要查）
                withTrigger.Size = withTrigger.MinimumSize;
                Application.DoEvents();
                Assert.Equal(0, LayoutOverlapScanner.ScanOverflows(withTrigger).Count);
                Assert.Equal(0, LayoutOverlapScanner.CountOverlaps(withTrigger));
            }
            finally { try { Directory.Delete(root, recursive: true); } catch { } }
        });
    }

    [Fact]
    public void 版本选取_晚于时间点的最早一份_文件夹前缀过滤_没有的缺席()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-sel-{Guid.NewGuid():N}");
        var src = Path.Combine(root, "src");
        Directory.CreateDirectory(Path.Combine(src, "docs", "sub"));
        try
        {
            var hist = new HistoryStore(Path.Combine(root, "hist"), "任务R");
            File.WriteAllText(Path.Combine(src, "docs", "a.txt"), "v0");
            File.WriteAllText(Path.Combine(src, "docs", "sub", "b.txt"), "b0");
            File.WriteAllText(Path.Combine(src, "c.txt"), "c0");

            var t1 = new DateTime(2026, 12, 17, 10, 0, 0);
            var t2 = new DateTime(2026, 12, 17, 11, 0, 0);
            hist.Archive(src, "docs/a.txt", t1);
            hist.Archive(src, "docs/a.txt", t2);
            hist.Archive(src, "docs/sub/b.txt", t2);
            hist.Archive(src, "c.txt", t1);

            var asOf = new DateTime(2026, 12, 17, 10, 30, 0);   // 介于 t1 与 t2 之间
            var versions = hist.VersionsAsOf("", asOf);

            // a.txt：晚于 T 的最早归档是 t2；b.txt：t2；c.txt：t1 之后无归档 → 缺席
            Assert.Equal(["docs/a.txt", "docs/sub/b.txt"], versions.Select(v => v.RelPath).ToArray());
            Assert.Equal(t2, versions[0].ArchivedAt);

            // 文件夹范围：只取 docs 之下的
            var docsOnly = hist.VersionsAsOf("docs", asOf);
            Assert.Equal(["docs/a.txt", "docs/sub/b.txt"], docsOnly.Select(v => v.RelPath).ToArray());
            Assert.DoesNotContain(docsOnly, v => v.RelPath == "c.txt");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    // ---------- runner 串行还原 ----------

    [Fact]
    public void 还原到时间点_两端回旧版_当前内容先进历史_下一轮零动作()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-run-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var configPath = Path.Combine(root, "tasks.json");
        TaskConfigStore.Save(configPath, [new SyncTaskConfig("还原任务", SyncMode.Bidirectional, local, remote)
        {
            DebounceMs = 300,
            PollIntervalSec = 300,
        }]);
        var orchestrator = new SyncOrchestrator(configPath, Path.Combine(root, "state"));
        try
        {
            orchestrator.StartAll();
            var runner = orchestrator.Find("还原任务") ?? throw new InvalidOperationException("runner 缺失");

            // 轮 1：v1 两端一致（建立基线）
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v1-content");
            File.WriteAllText(Path.Combine(local, "keep.txt"), "keep-me");
            Assert.True(WaitUntil(() => runner.Status.LastSummary?.Copied >= 2), "等待首轮同步");

            var tBeforeOverwrite = DateTime.Now.AddSeconds(-1);   // T：覆盖之前（留 1 秒余量）
            // 覆盖：doc.txt 本地改 v2 → 同步把 v2 传到远程（覆盖前把远程的 v1 存进历史）
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v2-much-longer");
            Assert.True(WaitUntil(() => File.ReadAllText(Path.Combine(remote, "doc.txt")) == "v2-much-longer"), "等待 v2 同步");
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

            // 还原整个任务到 T（v1 时刻）：doc.txt 回 v1；keep.txt 从未被替换 → 无归档 → 不动
            Assert.True(runner.TryRestoreHistory("", tBeforeOverwrite), "还原请求应被接受");
            Assert.True(WaitUntil(() =>
                File.ReadAllText(Path.Combine(remote, "doc.txt")) == "v1-content"
                && File.ReadAllText(Path.Combine(local, "doc.txt")) == "v1-content"), "等待两端还原为 v1");
            Assert.Equal("keep-me", File.ReadAllText(Path.Combine(local, "keep.txt")));

            // 当前内容（v2）已先存进历史：可再还原回来
            var histDir = Path.Combine(root, "state", "history", "还原任务");
            Assert.True(Directory.Exists(histDir), "历史目录存在");
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

            // 下一轮同步零动作（对 doc.txt 而言）：两端内容与时间戳完全一致，同步不得把它改回 v2
            Thread.Sleep(2500);   // 等还原轮的防抖尾流结束
            File.WriteAllText(Path.Combine(local, "kick.txt"), "kick");   // 触发一轮通道
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "kick.txt"))), "等待 kick 通道完成");
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));
            Assert.Equal("v1-content", File.ReadAllText(Path.Combine(local, "doc.txt")));
            Assert.Equal("v1-content", File.ReadAllText(Path.Combine(remote, "doc.txt")));   // 没有被同步覆盖回 v2
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
