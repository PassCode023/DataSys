using DataSys.App;
using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.History;
using DataSys.Core.Logging;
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

    /// <summary>等待条件里读同步目录中的文件：引擎落位的一瞬文件被占用，直接读会抛 IO 异常——读不到当作还没就绪。</summary>
    private static string? TryRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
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
                using var withTrigger = DesignSize.Form(new HistoryForm("t", Path.Combine(root, "hist"), root + "\\l", root + "\\r",
                    restoreTrigger: (_, _) => true));
                using var without = DesignSize.Form(new HistoryForm("t", Path.Combine(root, "hist"), root + "\\l", root + "\\r"));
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

            // 轮 1：v1 两端一致（建立基线）。首轮手动通道在启动瞬间就开跑，两个文件可能分落两轮——
            // 按磁盘现状等，不按「单轮摘要里复制了 2 个」等（旧断言偶发超时）
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v1-content");
            File.WriteAllText(Path.Combine(local, "keep.txt"), "keep-me");
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "doc.txt")) && File.Exists(Path.Combine(remote, "keep.txt"))),
                "等待首轮同步");

            var tBeforeOverwrite = DateTime.Now.AddSeconds(-1);   // T：覆盖之前（留 1 秒余量）
            // 覆盖：doc.txt 本地改 v2 → 同步把 v2 传到远程（覆盖前把远程的 v1 存进历史）
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v2-much-longer");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "v2-much-longer"), "等待 v2 同步");
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

            // 还原整个任务到 T（v1 时刻）：doc.txt 回 v1；keep.txt 从未被替换 → 无归档 → 不动
            Assert.True(runner.TryRestoreHistory("", tBeforeOverwrite), "还原请求应被接受");
            Assert.True(WaitUntil(() =>
                TryRead(Path.Combine(remote, "doc.txt")) == "v1-content"
                && TryRead(Path.Combine(local, "doc.txt")) == "v1-content"), "等待两端还原为 v1");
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

    // ---------- v2.0.1：发布后代码评估发现的三处还原缺陷 ----------

    private static SyncTaskRunner StartRestoreTask(string root, string taskName, int maxVersions, out DataSys.Core.Runtime.SyncOrchestrator orchestrator)
    {
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        TaskConfigStore.Save(Path.Combine(root, "tasks.json"),
        [
            new SyncTaskConfig(taskName, SyncMode.Bidirectional, local, remote)
            {
                DebounceMs = 300,
                PollIntervalSec = 300,
                HistoryMaxVersions = maxVersions,
            },
        ]);
        orchestrator = new SyncOrchestrator(Path.Combine(root, "tasks.json"), Path.Combine(root, "state"));
        orchestrator.StartAll();
        return orchestrator.Find(taskName) ?? throw new InvalidOperationException("runner 缺失");
    }

    private static void WaitIdle(SyncTaskRunner runner) => Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "等待任务空闲");

    [Fact]
    public void 版本数已满时还原_不得淘汰正要还原的那一份()
    {
        // 旧实现先给当前内容存档再去取要还原的版本：存档触发份数清理，被淘汰的正是「晚于时间点的最早一份」
        // ——也就是手里要还原的那一份，随后读取失败，这一版内容永久丢失
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-cap-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        var runner = StartRestoreTask(root, "满额还原", maxVersions: 2, out var orchestrator);
        var summaries = new List<SyncPassSummary>();
        runner.PassCompleted += (_, e) => { lock (summaries) summaries.Add(e.Summary); };
        try
        {
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v1");
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "doc.txt"))), "等待首轮同步");
            WaitIdle(runner);
            var t = DateTime.Now.AddSeconds(-1);   // T：第一次覆盖之前

            File.WriteAllText(Path.Combine(local, "doc.txt"), "v2-longer");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "v2-longer"), "等待 v2 同步");
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v3-longest");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "v3-longest"), "等待 v3 同步");
            WaitIdle(runner);   // 历史库里：v1@t1、v2@t2（已是 2 份满额）

            Assert.True(runner.TryRestoreHistory("", t), "还原请求应被接受");
            Assert.True(WaitUntil(() =>
                TryRead(Path.Combine(local, "doc.txt")) == "v1"
                && TryRead(Path.Combine(remote, "doc.txt")) == "v1"), "等待还原为 v1（最早的那一份）");
            Assert.True(WaitUntil(() => { lock (summaries) return summaries.Any(s => s.ScanNote?.Contains("历史还原") == true); }),
                "应有一轮历史还原通道的摘要");
            Thread.Sleep(1500);   // 让还原写入的尾流事件落定，再看还原通道的最终结果
            SyncPassSummary restore;
            lock (summaries) restore = summaries.Last(s => s.ScanNote?.Contains("历史还原") == true);
            Assert.Equal(0, restore.Failed);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 单版本还原_走通道串行_当前内容先存档_不留临时文件_下一轮零动作()
    {
        // v1.9 起「还原此版本」一直在界面线程上直接往两端覆盖：不存档、不原子、与同步通道并发。
        // v2.0.1 下沉到通道循环内，与文件夹还原同一条路径
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-one-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        var runner = StartRestoreTask(root, "单版本还原", maxVersions: 10, out var orchestrator);
        try
        {
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v1");
            Assert.True(WaitUntil(() => runner.Status.LastSummary?.Copied >= 1), "等待首轮同步");
            File.WriteAllText(Path.Combine(local, "doc.txt"), "v2-much-longer");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "v2-much-longer"), "等待 v2 同步");
            WaitIdle(runner);

            var store = new HistoryStore(Path.Combine(root, "state", "history"), "单版本还原");
            var v1 = store.ListAll().Single(v => File.ReadAllText(v.ArchivePath) == "v1");

            // 只接受本任务历史库里的归档
            var foreign = new HistoryStore.HistoryVersion(Path.Combine(root, "elsewhere.txt"), "doc.txt", DateTime.Now, 2);
            Assert.False(runner.TryRestoreVersion(foreign));

            var summaries = new List<SyncPassSummary>();
            runner.PassCompleted += (_, e) => { lock (summaries) summaries.Add(e.Summary); };
            Assert.True(runner.TryRestoreVersion(v1), "单版本还原请求应被接受");
            Assert.True(WaitUntil(() =>
                TryRead(Path.Combine(local, "doc.txt")) == "v1"
                && TryRead(Path.Combine(remote, "doc.txt")) == "v1"), "等待两端还原为 v1");
            WaitIdle(runner);

            Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(local, "doc.txt")), File.GetLastWriteTimeUtc(Path.Combine(remote, "doc.txt")));
            Assert.Empty(Directory.GetFiles(local, "*.datasync-tmp", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(remote, "*.datasync-tmp", SearchOption.AllDirectories));
            Assert.Contains(store.ListAll(), v => File.ReadAllText(v.ArchivePath) == "v2-much-longer");   // 当前内容已存档：可撤销

            // 下一轮同步零动作（对 doc.txt 而言）：两端内容与时间戳完全一致。
            // 还原之后的每一轮通道都不得动 doc.txt：不删除、不冲突、除 kick.txt 外不复制
            Thread.Sleep(2500);   // 等还原轮的防抖尾流结束
            File.WriteAllText(Path.Combine(local, "kick.txt"), "kick");
            Assert.True(WaitUntil(() => File.Exists(Path.Combine(remote, "kick.txt"))), "等待 kick 通道完成");
            WaitIdle(runner);
            Assert.Equal("v1", File.ReadAllText(Path.Combine(local, "doc.txt")));
            Assert.Equal("v1", File.ReadAllText(Path.Combine(remote, "doc.txt")));
            Assert.Empty(Directory.GetFiles(remote, "*.conflict-*"));
            List<SyncPassSummary> afterRestore;
            lock (summaries) afterRestore = summaries.SkipWhile(s => s.ScanNote?.Contains("历史还原") != true).Skip(1).ToList();
            Assert.NotEmpty(afterRestore);   // 至少有 kick 那一轮
            Assert.All(afterRestore, s =>
            {
                Assert.Equal(0, s.Deleted);
                Assert.Equal(0, s.Conflicts);
                Assert.InRange(s.Copied, 0, 1);   // 至多 kick.txt 一个
            });
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ---------- 界面入口（v2.0.1） ----------

    [Fact]
    public void 还原条_默认窗宽下一行放得下_且右侧留有余量()
    {
        // v2.0.0 的还原条从没进门禁截图（门禁构造的是不带触发入口的空窗体）：实测默认窗宽下按钮就被
        // 挤到第二行。这里用真实布局后的控件边界锁定「一行放得下且有余量」，不凭字宽估算
        LayoutGateTests.StaRun(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-ui4-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(root, "hist"));
            try
            {
                using var form = DesignSize.Form(new HistoryForm("t", Path.Combine(root, "hist"), root + "\\l", root + "\\r",
                    restoreTrigger: (_, _) => true));
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-20000, -20000);
                form.Show();
                Application.DoEvents();

                var strip = (FlowLayoutPanel)form.RestoreFolderButton.Parent!;
                var dump = string.Join(" | ", strip.Controls.Cast<Control>()
                    .Select(c => $"{c.GetType().Name}[{c.Left},{c.Top},{c.Width}x{c.Height}]"));
                // 标签（20 高）与输入框（23 高）顶边本来就不等：按垂直中心是否都落在第一行判定换行
                var rowTop = strip.Controls.Cast<Control>().Min(c => c.Top);
                var rowHeight = strip.Controls.Cast<Control>().Max(c => c.Height);
                Assert.All(strip.Controls.Cast<Control>(), c =>
                    Assert.True(rowTop <= c.Top + c.Height / 2.0 && c.Top + c.Height / 2.0 <= rowTop + rowHeight,
                        $"还原条换行了：{dump} / 条宽 {strip.ClientSize.Width}"));
                var rightEdge = strip.Controls.Cast<Control>().Max(c => c.Right);
                var slack = strip.ClientSize.Width - strip.Padding.Right - rightEdge;
                Assert.True(slack >= 8, $"还原条右侧余量只有 {slack}px（一行右缘 {rightEdge} / 可用到 {strip.ClientSize.Width - strip.Padding.Right}）：{dump}");
            }
            finally { try { Directory.Delete(root, recursive: true); } catch { } }
        });
    }

    [Fact]
    public void 还原此版本按钮_有触发入口且选中版本才可用_没有入口时选中了也禁用()
    {
        LayoutGateTests.StaRun(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-ui2-{Guid.NewGuid():N}");
            var hist = Path.Combine(root, "hist");
            var l = Path.Combine(root, "l");
            var r = Path.Combine(root, "r");
            Directory.CreateDirectory(Path.Combine(hist, "t"));
            Directory.CreateDirectory(l);
            try
            {
                File.WriteAllText(Path.Combine(l, "doc.txt"), "v1");
                Assert.True(new HistoryStore(hist, "t").Archive(l, "doc.txt", new DateTime(2026, 12, 1, 8, 0, 0)).Ok);

                using var withTrigger = DesignSize.Form(new HistoryForm("t", hist, l, r, restoreVersionTrigger: _ => true));
                using var without = DesignSize.Form(new HistoryForm("t", hist, l, r));
                foreach (var f in new[] { withTrigger, without })
                {
                    f.Reload("t", hist);
                    f.SelectFile(0);
                    _ = f.VersionList.Handle;   // 离屏窗体无句柄时 Selected=true 是无操作（既有坑）
                    f.VersionList.Items[0].Selected = true;
                }
                Assert.True(withTrigger.SaveAsEnabled);
                Assert.True(withTrigger.CanRestoreSelected);
                Assert.True(without.SaveAsEnabled);            // 另存为不依赖任务运行
                Assert.False(without.CanRestoreSelected);       // 没有交通道入口：不能还原（否则只能退回界面线程直写）
            }
            finally { try { Directory.Delete(root, recursive: true); } catch { } }
        });
    }

    [Fact]
    public void 另存为_路径是否在同步目录内_只认根目录及其子路径()
    {
        // S2-d：存到同步目录内的文件会被同步到另一端——提示要落在这个判定上
        LayoutGateTests.StaRun(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-ui3-{Guid.NewGuid():N}");
            var l = Path.Combine(root, "data");
            Directory.CreateDirectory(l);
            try
            {
                using var form = DesignSize.Form(new HistoryForm("t", Path.Combine(root, "hist"), l, ""));
                Assert.Equal(l, form.SyncRootContaining(Path.Combine(l, "sub", "x.txt")));
                Assert.Equal(l, form.SyncRootContaining(Path.Combine(l, "X.TXT")));              // 大小写不敏感
                Assert.Null(form.SyncRootContaining(Path.Combine(root, "data2", "x.txt")));       // 前缀相同的兄弟目录不算
                Assert.Null(form.SyncRootContaining(Path.Combine(root, "elsewhere", "x.txt")));
                Assert.Null(form.SyncRootContaining(Path.Combine(root, "hist")));                 // 空的远程根不参与
            }
            finally { try { Directory.Delete(root, recursive: true); } catch { } }
        });
    }

    [Theory]
    [InlineData(1234, 5000, 240.0, 15.7, "「样例」全量内容校验：已校验 1,234/5,000 个文件（240 个/秒），预计剩余约 16 秒")]
    [InlineData(0, 5000, null, null, "「样例」全量内容校验：已校验 0/5,000 个文件")]
    [InlineData(5000, 5000, 0.0, 0.4, "「样例」全量内容校验：已校验 5,000/5,000 个文件")]
    public void 内容校验头部_带总数_速率与剩余时间数据不足时不显示(int done, int total, double? rate, double? eta, string expected)
    {
        // v2.0.0 的校验进度只有「已校验 N 个文件」：没有总数、没有剩余时间，百万文件级的校验看起来像卡死
        Assert.Equal(expected, "「样例」" + MainForm.BuildVerifyHead(done, total, rate, eta));
    }

    [Fact]
    public void 还原时一端被占用_该文件失败不留临时文件_其余文件照常还原()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-locked-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        var runner = StartRestoreTask(root, "占用还原", maxVersions: 10, out var orchestrator);
        try
        {
            File.WriteAllText(Path.Combine(local, "doc.txt"), "d1");
            File.WriteAllText(Path.Combine(local, "other.txt"), "o1");
            Assert.True(WaitUntil(() => runner.Status.LastSummary?.Copied >= 2), "等待首轮同步");
            WaitIdle(runner);
            var t = DateTime.Now.AddSeconds(-1);

            File.WriteAllText(Path.Combine(local, "doc.txt"), "d2-longer");
            File.WriteAllText(Path.Combine(local, "other.txt"), "o2-longer");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "d2-longer"
                                 && TryRead(Path.Combine(remote, "other.txt")) == "o2-longer"), "等待覆盖同步");
            WaitIdle(runner);

            var lockedPath = Path.Combine(remote, "other.txt");
            var summaries = new List<SyncPassSummary>();
            runner.PassCompleted += (_, e) => { lock (summaries) summaries.Add(e.Summary); };
            using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))   // 远程的 other.txt 被独占
            {
                Assert.True(runner.TryRestoreHistory("", t), "还原请求应被接受");
                Assert.True(WaitUntil(() => { lock (summaries) return summaries.Any(s => s.ScanNote?.Contains("历史还原") == true); }), "等待还原通道");
                WaitIdle(runner);
                SyncPassSummary restore;
                lock (summaries) restore = summaries.First(s => s.ScanNote?.Contains("历史还原") == true);
                Assert.Equal(1, restore.Failed);                        // other.txt：远程写不进去
                Assert.Empty(Directory.GetFiles(remote, "*.datasync-tmp"));   // 失败不留半截
                Assert.Empty(Directory.GetFiles(local, "*.datasync-tmp"));
                Assert.Equal("o2-longer", File.ReadAllText(Path.Combine(local, "other.txt")));   // v2.0.2：失败的文件两端都不动（旧实现本地已被改掉）
            }
            Assert.Equal("o2-longer", File.ReadAllText(lockedPath));       // 被占用的一端原样（独占期间未被替换）
            Assert.Equal("d1", File.ReadAllText(Path.Combine(local, "doc.txt")));   // 其余文件照常还原
            Assert.Equal("d1", File.ReadAllText(Path.Combine(remote, "doc.txt")));
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ---------- v2.0.3：还原体验（预览计数 / 文件夹建议 / 进度 / 取消 / 失败重试） ----------

    private sealed class RestoreGate
    {
        public volatile bool Armed;
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ManualResetEventSlim Release = new(false);
    }

    [Fact]
    public void 还原预览计数与历史窗体_文件夹下拉建议和取消按钮状态()
    {
        LayoutGateTests.StaRun(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-v203-{Guid.NewGuid():N}");
            var src = Path.Combine(root, "src");
            var histRoot = Path.Combine(root, "hist");
            var l = Path.Combine(root, "L");
            var r = Path.Combine(root, "R");
            Directory.CreateDirectory(Path.Combine(src, "docs", "sub"));
            Directory.CreateDirectory(Path.Combine(src, "other"));
            Directory.CreateDirectory(l);
            Directory.CreateDirectory(r);
            try
            {
                var hist = new HistoryStore(histRoot, "任务T");
                var t1 = new DateTime(2026, 12, 17, 10, 0, 0);
                var t2 = new DateTime(2026, 12, 17, 11, 0, 0);
                File.WriteAllText(Path.Combine(src, "docs", "a.txt"), "a1");
                File.WriteAllText(Path.Combine(src, "docs", "sub", "b.txt"), "b1");
                File.WriteAllText(Path.Combine(src, "other", "c.txt"), "c1");
                hist.Archive(src, "docs/a.txt", t1);
                File.WriteAllText(Path.Combine(src, "docs", "a.txt"), "a2");
                hist.Archive(src, "docs/a.txt", t2);
                hist.Archive(src, "docs/sub/b.txt", t1);
                hist.Archive(src, "other/c.txt", t2);

                var all = hist.ListAll();
                var asOf = t1.AddMinutes(30);
                var docsVersions = hist.VersionsAsOf("docs", asOf);
                Assert.Equal(["docs/a.txt"], docsVersions.Select(v => v.RelPath).ToArray());
                var docsCounts = HistoryForm.PreviewCounts("docs", docsVersions, all);
                Assert.Equal(1, docsCounts.ToRestore);
                Assert.Equal(1, docsCounts.Keep);   // docs/sub/b.txt 在该时间点之后没有归档 → 保持不动
                var allCounts = HistoryForm.PreviewCounts("", hist.VersionsAsOf("", asOf), all);
                Assert.Equal(2, allCounts.ToRestore);
                Assert.Equal(1, allCounts.Keep);

                var active = false;
                using var form = DesignSize.Form(new HistoryForm("任务T", histRoot, l, r,
                    restoreTrigger: (_, _) => true,
                    restoreVersionTrigger: _ => true,
                    restoreInProgress: () => active,
                    cancelRestoreTrigger: () => true));
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-20000, -20000);
                form.Show();
                Application.DoEvents();
                form.Reload("任务T", histRoot);

                Assert.Equal(["docs", "docs/sub", "other"],
                    form.FolderBox.Items.Cast<object>().Select(x => x.ToString()).ToArray());
                Assert.Equal("还原到该时间点…", form.RestoreFolderButton.Text);

                active = true;
                form.RefreshRestoreButton();
                Assert.Equal("取消还原", form.RestoreFolderButton.Text);
                Assert.False(form.FolderBox.Enabled);
                Assert.True(form.RestoreFolderButton.Enabled);

                active = false;
                form.RefreshRestoreButton();
                Assert.Equal("还原到该时间点…", form.RestoreFolderButton.Text);
                Assert.True(form.FolderBox.Enabled);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        });
    }

    [Fact]
    public void 还原失败_保留失败标记_解除占用后重试成功并清除标记()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-retry-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        var runner = StartRestoreTask(root, "失败重试", maxVersions: 10, out var orchestrator);
        var summaries = new List<SyncPassSummary>();
        runner.PassCompleted += (_, e) => { lock (summaries) summaries.Add(e.Summary); };
        try
        {
            File.WriteAllText(Path.Combine(local, "doc.txt"), "d1");
            File.WriteAllText(Path.Combine(local, "other.txt"), "o1");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "d1"
                                         && TryRead(Path.Combine(remote, "other.txt")) == "o1"), "等待首轮同步");
            WaitIdle(runner);
            var t = DateTime.Now.AddSeconds(-1);
            File.WriteAllText(Path.Combine(local, "doc.txt"), "d2-longer");
            File.WriteAllText(Path.Combine(local, "other.txt"), "o2-longer");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "doc.txt")) == "d2-longer"
                                         && TryRead(Path.Combine(remote, "other.txt")) == "o2-longer"), "等待覆盖同步");
            WaitIdle(runner);

            var lockedPath = Path.Combine(remote, "other.txt");
            using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.True(runner.TryRestoreHistory("", t), "还原请求应被接受");
                Assert.True(WaitUntil(() => { lock (summaries) return summaries.Any(s => s.ScanNote?.StartsWith("历史还原") == true); }), "等待还原通道");
                WaitIdle(runner);
                SyncPassSummary failed;
                lock (summaries) failed = summaries.First(s => s.ScanNote?.StartsWith("历史还原") == true);
                Assert.Equal(1, failed.Failed);
                Assert.True(runner.HasFailedRestoreToRetry, "有失败文件的还原应留下重试入口");
                Assert.False(runner.TryCancelRestore(), "没有排队/执行中的还原时取消应返回 false");
            }

            int before;
            lock (summaries) before = summaries.Count;
            Assert.True(runner.TryRetryLastRestore(), "解除占用后应能一键重试上次还原");
            Assert.False(runner.HasFailedRestoreToRetry, "重试已排队，旧失败标记清除");
            Assert.True(WaitUntil(() =>
            {
                lock (summaries) return summaries.Skip(before).Any(s => s.ScanNote?.StartsWith("历史还原") == true && s.Failed == 0);
            }), "等待重试还原成功");
            WaitIdle(runner);

            Assert.Equal("d1", File.ReadAllText(Path.Combine(local, "doc.txt")));
            Assert.Equal("d1", File.ReadAllText(Path.Combine(remote, "doc.txt")));
            Assert.Equal("o1", File.ReadAllText(Path.Combine(local, "other.txt")));
            Assert.Equal("o1", File.ReadAllText(Path.Combine(remote, "other.txt")));
            Assert.False(runner.HasFailedRestoreToRetry);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 还原可取消_当前文件完成后停止_其余保持不动_摘要标注已取消()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-hrest-cancel-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var gate = new RestoreGate();
        var config = new SyncTaskConfig("取消还原", SyncMode.Bidirectional, local, remote)
        {
            DebounceMs = 200,
            PollIntervalSec = 3600,
        };
        using var runner = new SyncTaskRunner(config, Path.Combine(root, "state", "state.db"),
            new FileSyncLogger(Path.Combine(root, "logs")),
            beforeRestoreFile: rel =>
            {
                if (gate.Armed && rel == "a.txt")
                {
                    gate.Entered.Set();
                    gate.Release.Wait(TimeSpan.FromSeconds(10));
                }
            });
        var summaries = new List<SyncPassSummary>();
        runner.PassCompleted += (_, e) => { lock (summaries) summaries.Add(e.Summary); };
        try
        {
            File.WriteAllText(Path.Combine(local, "a.txt"), "v1");
            File.WriteAllText(Path.Combine(local, "b.txt"), "v1");
            runner.Start();
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "a.txt")) == "v1"
                                         && TryRead(Path.Combine(remote, "b.txt")) == "v1"), "等待首轮同步");
            WaitIdle(runner);

            var t = DateTime.Now.AddSeconds(-1);
            File.WriteAllText(Path.Combine(local, "a.txt"), "v2-longer");
            File.WriteAllText(Path.Combine(local, "b.txt"), "v2-longer");
            Assert.True(WaitUntil(() => TryRead(Path.Combine(remote, "a.txt")) == "v2-longer"
                                         && TryRead(Path.Combine(remote, "b.txt")) == "v2-longer"), "等待覆盖同步（旧版进历史库）");
            WaitIdle(runner);

            gate.Armed = true;
            Assert.True(runner.TryRestoreHistory("", t), "还原请求应被接受");
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(10)), "还原应开始处理 a.txt");
            Assert.True(runner.Status.Live is { BytesTotal: > 0 }, "还原进度事件应携带版本字节合计");
            Assert.True(runner.IsRestorePendingOrRunning, "取消前应处于还原进行中");
            Assert.True(runner.TryCancelRestore(), "应能取消进行中的还原");
            gate.Release.Set();
            Assert.True(WaitUntil(() => { lock (summaries) return summaries.Any(s => s.ScanNote?.StartsWith("历史还原已取消") == true); }),
                "应发布已取消摘要");
            WaitIdle(runner);

            SyncPassSummary canceled;
            lock (summaries) canceled = summaries.First(s => s.ScanNote?.StartsWith("历史还原已取消") == true);
            Assert.Equal(0, canceled.Failed);
            Assert.Contains("已还原 1 个文件", canceled.ScanNote);
            // 取消发生在 a.txt 处理期间：当前文件完成后停止 → a 两端还原为 v1，未轮到的 b 两端保持 v2
            Assert.Equal("v1", File.ReadAllText(Path.Combine(local, "a.txt")));
            Assert.Equal("v1", File.ReadAllText(Path.Combine(remote, "a.txt")));
            Assert.Equal("v2-longer", File.ReadAllText(Path.Combine(local, "b.txt")));
            Assert.Equal("v2-longer", File.ReadAllText(Path.Combine(remote, "b.txt")));
        }
        finally
        {
            gate.Release.Set();
            runner.Stop();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
