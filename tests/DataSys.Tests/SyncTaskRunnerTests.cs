using DataSys.Core;
using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>任务运行时集成：真实 FileSystemWatcher + 防抖 + 轮询 + 重试队列。使用临时目录与小时间参数。</summary>
[Collection("ui-serial")]
public class SyncTaskRunnerTests : IDisposable
{
    private readonly string _local = MkDir("l");
    private readonly string _remote = MkDir("r");

    private static string MkDir(string tag)
    {
        var p = Path.Combine(Path.GetTempPath(), $"datasync-rt-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(p);
        return p;
    }

    private static string DbPath() => Path.Combine(Path.GetTempPath(), $"datasync-rt-{Guid.NewGuid():N}.db");

    private string L(string name) => Path.Combine(_local, name);
    private string R(string name) => Path.Combine(_remote, name);

    /// <summary>轮询等待条件成立，超时返回 false（避免测试卡死）。</summary>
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

    private static SyncTaskConfig Config(SyncMode mode, string local, string remote,
        int debounceMs = 200, int pollIntervalSec = 3600) =>
        new("t", mode, local, remote)
        {
            DebounceMs = debounceMs,
            PollIntervalSec = pollIntervalSec,
        };

    public void Dispose()
    {
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
    }

    /// <summary>v1.7.4：任务配置里的限速必须接到通道（旧版 SyncPassOptions 没传 SpeedLimitBytesPerSecond，设置无效）。</summary>
    [Fact]
    public void 任务配置的限速_接线到通道选项()
    {
        SyncPassOptions? captured = null;
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _local, _remote)
            {
                DebounceMs = 200,
                PollIntervalSec = 3600,
                SpeedLimitKBps = 2048,
            },
            DbPath(), null, null, options =>
            {
                captured = options;
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });

        runner.Start();
        Assert.True(WaitUntil(() => captured is not null), "首轮通道应执行");
        Assert.Equal(2048L * 1024, captured!.SpeedLimitBytesPerSecond);
        runner.Stop();
    }

    /// <summary>v1.7.4：限速为 0（不限速）时通道选项不带限速值。</summary>
    [Fact]
    public void 限速为零_通道不限速()
    {
        SyncPassOptions? captured = null;
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _local, _remote)
            {
                DebounceMs = 200,
                PollIntervalSec = 3600,
                SpeedLimitKBps = 0,
            },
            DbPath(), null, null, options =>
            {
                captured = options;
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });

        runner.Start();
        Assert.True(WaitUntil(() => captured is not null), "首轮通道应执行");
        Assert.Null(captured!.SpeedLimitBytesPerSecond);
        runner.Stop();
    }

    /// <summary>v1.7.5：启动首轮（含复制新建目录）之后不得跟多余空扫描。实测启用监听时 Windows 会对
    /// 已存在的子目录补发 Changed（目录元数据）事件——按真实改动处理会让每个带子目录的任务
    /// 启动后必跟一轮空的全量扫描（大树任务=启动多扫一遍整树）。目录只看存在性（与比对器同口径），
    /// 其元数据变化必然伴随 Created/Deleted/Renamed 事件（需要响应的都在那里面），Changed 一律忽略。</summary>
    [Fact]
    public void 启动首轮复制新建目录后_目录的Changed不触发多余空扫描()
    {
        Directory.CreateDirectory(L("sub"));
        File.WriteAllText(Path.Combine(L("sub"), "b.txt"), "data");
        File.WriteAllText(L("a.txt"), "data");
        using var runner = new SyncTaskRunner(
            Config(SyncMode.ToRemote, _local, _remote, debounceMs: 300, pollIntervalSec: 3600), DbPath());
        var passCount = 0;
        runner.PassCompleted += (_, _) => Interlocked.Increment(ref passCount);

        runner.Start();

        Assert.True(WaitUntil(() => File.Exists(R("sub/b.txt")) && File.Exists(R("a.txt"))), "首轮应复制落位");
        Thread.Sleep(1500);   // 覆盖 300ms 防抖窗 + 事件投递延迟
        Assert.True(Volatile.Read(ref passCount) == 1,
            $"启动首轮后跑了 {Volatile.Read(ref passCount)} 轮（应为 1：目录的 Changed 不得触发同步）");
    }

    /// <summary>v1.7.5：正斜杠任务路径下手写配置的用户（配置对手写格式宽容）不得让回声抑制失效。
    /// 实测 FSW 事件路径保留根路径里的正斜杠、自身分隔符用反斜杠（混合写法），与回声索引键的
    /// 规范化写法字符串比对不上——每轮有写入的同步之后必跟一轮空的全量扫描。双端统一规范化分隔符。</summary>
    [Fact]
    public void 正斜杠任务路径_回声抑制不受影响_启动首轮后无多余空扫描()
    {
        Directory.CreateDirectory(L("sub"));
        File.WriteAllText(Path.Combine(L("sub"), "b.txt"), "data");
        File.WriteAllText(L("a.txt"), "data");
        using var runner = new SyncTaskRunner(
            Config(SyncMode.ToRemote, _local.Replace('\\', '/'), _remote.Replace('\\', '/'),
                debounceMs: 300, pollIntervalSec: 3600), DbPath());
        var passCount = 0;
        runner.PassCompleted += (_, _) => Interlocked.Increment(ref passCount);

        runner.Start();

        Assert.True(WaitUntil(() => File.Exists(R("sub/b.txt")) && File.Exists(R("a.txt"))), "首轮应复制落位");
        Thread.Sleep(1500);   // 覆盖 300ms 防抖窗 + 事件投递延迟
        Assert.True(Volatile.Read(ref passCount) == 1,
            $"启动首轮后跑了 {Volatile.Read(ref passCount)} 轮（应为 1：正斜杠路径不得破坏回声抑制）");
    }

    /// <summary>v1.7.5：配置里手写 8.3 短名路径（从 dir /x、旧对话框复制来的）不得让回声抑制失效：
    /// FSW 事件按配置原样报短名，引擎 FullPath（内含 GetFullPath）却产出展开后的长名——
    /// 不在入口统一规范化的话，两边永远对不上，每轮有写入的同步之后必跟一轮空的全量扫描
    /// （真实 exe 烟测诊断锁定：回声键=长名、事件=短名，逐字节不一致）。</summary>
    [Fact]
    public void 八点三短名任务路径_回声抑制不受影响_启动首轮后无多余空扫描()
    {
        var localRoot = Path.Combine(_local, "datasync-local-root-with-a-very-long-name-for-short-alias");
        var remoteRoot = Path.Combine(_remote, "datasync-remote-root-with-a-very-long-name-for-short-alias");
        Directory.CreateDirectory(localRoot);
        Directory.CreateDirectory(remoteRoot);
        Directory.CreateDirectory(Path.Combine(localRoot, "sub"));
        File.WriteAllText(Path.Combine(localRoot, "plain.txt"), "data");
        File.WriteAllText(Path.Combine(localRoot, "sub", "b.txt"), "data");

        var localShort = GetShortPath(localRoot);
        var remoteShort = GetShortPath(remoteRoot);
        if (localShort is null || remoteShort is null)
            return;   // 卷禁用了 8.3 短名：场景不成立

        using var runner = new SyncTaskRunner(
            Config(SyncMode.ToRemote, localShort, remoteShort, debounceMs: 300, pollIntervalSec: 3600),
            DbPath());
        var passCount = 0;
        runner.PassCompleted += (_, _) => Interlocked.Increment(ref passCount);

        runner.Start();

        Assert.True(WaitUntil(() => File.Exists(Path.Combine(remoteRoot, "plain.txt"))
                               && File.Exists(Path.Combine(remoteRoot, "sub", "b.txt"))), "首轮应复制落位");
        Thread.Sleep(1500);   // 覆盖 300ms 防抖窗 + 事件投递延迟
        Assert.True(Volatile.Read(ref passCount) == 1,
            $"启动首轮后跑了 {Volatile.Read(ref passCount)} 轮（应为 1：短名路径不得破坏回声抑制）");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string lpszLongPath, System.Text.StringBuilder lpszShortPath, uint cchBuffer);

    /// <summary>取路径的 8.3 短名形式；取不到（卷禁用 8.3 或无需别名）返回 null。</summary>
    private static string? GetShortPath(string path)
    {
        var sb = new System.Text.StringBuilder(1024);
        var n = GetShortPathNameW(path, sb, (uint)sb.Capacity);
        if (n <= 0 || n >= sb.Capacity) return null;
        var shortForm = sb.ToString(0, (int)n);
        return string.Equals(shortForm, path, StringComparison.OrdinalIgnoreCase) ? null : shortForm;
    }

    /// <summary>v1.7.4：真实引擎复制写的是「tmp + 改名」，tmp 的监听事件必须被回声抑制——
    /// 否则每个复制轮之后必跟一轮空扫描（真实引擎回归；v1.7.0 的替身测试没有临时文件，拦不住）。</summary>
    [Fact]
    public void 复制轮之后_临时文件回声被抑制_不再补跑空扫描()
    {
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _local, _remote)
            {
                DebounceMs = 200,
                PollIntervalSec = 3600,
            },
            DbPath());
        var passCount = 0;
        runner.PassCompleted += (_, _) => Interlocked.Increment(ref passCount);

        runner.Start();
        Assert.True(WaitUntil(() => Volatile.Read(ref passCount) >= 1), "首轮完成");

        File.WriteAllText(Path.Combine(_local, "a.txt"), "data");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_remote, "a.txt"))), "复制应完成");

        Thread.Sleep(2500);   // 覆盖防抖窗 + watcher 事件投递延迟；有 bug 时这里会跑出回声空轮

        Assert.True(Volatile.Read(ref passCount) <= 2,
            $"复制轮后不应补跑空扫描：3.5 秒内跑了 {passCount} 轮（首轮+复制轮为正常）");
    }

    /// <summary>v1.7.4：用户随后删除引擎刚写入的文件——事件按路径命中回声索引，但元数据已对不上
    /// （文件没了），必须按真实改动触发通道。旧实现按路径直接吞掉，删除永远不传播
    /// （v1.7.3 及以前靠「回声空轮清空索引」意外自愈）。</summary>
    [Fact]
    public void 用户删除刚同步的文件_事件不被回声吞掉_删除照常传播()
    {
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.Bidirectional, _local, _remote)
            {
                DebounceMs = 200,
                PollIntervalSec = 3600,
            },
            DbPath());

        runner.Start();
        File.WriteAllText(Path.Combine(_local, "a.txt"), "data");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_remote, "a.txt"))), "先同步落位");
        Thread.Sleep(1200);   // 越过回声收尾窗口

        File.Delete(Path.Combine(_remote, "a.txt"));   // 在引擎刚写入的一侧删除
        Assert.True(WaitUntil(() => !File.Exists(Path.Combine(_local, "a.txt")), timeoutMs: 5000),
            "删除刚同步的文件应照常传播到对端");
    }

    /// <summary>v1.7.4：用户随后修改引擎刚写入的文件（长度变化）——不被回声吞掉，照常传回对端。</summary>
    [Fact]
    public void 用户修改刚同步的文件_事件不被回声吞掉_修改照常传播()
    {
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.Bidirectional, _local, _remote)
            {
                DebounceMs = 200,
                PollIntervalSec = 3600,
            },
            DbPath());

        runner.Start();
        File.WriteAllText(Path.Combine(_local, "a.txt"), "v1");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_remote, "a.txt")) && File.ReadAllText(Path.Combine(_remote, "a.txt")) == "v1"), "先同步落位");
        Thread.Sleep(1200);

        File.WriteAllText(Path.Combine(_remote, "a.txt"), "v2-edited-longer");
        Assert.True(WaitUntil(() => File.ReadAllText(Path.Combine(_local, "a.txt")) == "v2-edited-longer", timeoutMs: 5000),
            "修改刚同步的文件应照常传回对端");
    }

    /// <summary>v1.7.4：用户在引擎刚同步的目录里新建文件——路径按「受影响目录的子项」命中索引，
    /// 但该路径引擎没写过且现在存在 → 用户新建，照常触发通道（旧实现按祖先关系直接吞掉）。</summary>
    [Fact]
    public void 用户在刚同步的目录里新建文件_照常传播()
    {
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.Bidirectional, _local, _remote)
            {
                DebounceMs = 200,
                PollIntervalSec = 3600,
            },
            DbPath());

        runner.Start();
        Directory.CreateDirectory(Path.Combine(_local, "d"));
        File.WriteAllText(Path.Combine(_local, "d", "old.txt"), "old");
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_remote, "d", "old.txt"))), "先同步落位");
        Thread.Sleep(1200);

        File.WriteAllText(Path.Combine(_remote, "d", "new.txt"), "brand-new");   // 在引擎刚写入的目录里新建
        Assert.True(WaitUntil(() => File.Exists(Path.Combine(_local, "d", "new.txt")), timeoutMs: 5000),
            "刚同步目录里的用户新建文件应照常同步");
    }

    [Fact]
    public void 通道进行中点立即同步_收尾后立即补跑_不丢失()
    {
        // v1.7.0：用户显式「立即同步」走独立 _manualSync 旗标，通道收尾后立即执行；
        // 旧实现与回声共用 _passRequested，会被 FinishLive 静默丢弃（点一次白点一次）
        var started = 0;
        var firstDone = new ManualResetEventSlim();
        var secondStarted = new ManualResetEventSlim();
        using var runner = new SyncTaskRunner(
            Config(SyncMode.Bidirectional, _local, _remote, pollIntervalSec: 3600), DbPath(),
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref started);
                if (n == 1)
                {
                    firstDone.Set();
                    Thread.Sleep(150);   // 首轮拖长，制造「通道进行中」窗口
                }
                else
                {
                    secondStarted.Set();
                }
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();
        Assert.True(firstDone.Wait(10_000), "首轮未开始");

        runner.TriggerNow();   // 通道进行中的用户点击
        Assert.True(secondStarted.Wait(10_000), "进行中的立即同步应在收尾后立即执行");
    }

    [Fact]
    public void 通道进行中的真实改动_收尾后照常防抖触发()
    {
        // v1.7.0 回声空轮修复的边界：进行中的事件无法当场判回声（受影响清单收尾才发布），
        // 收尾解除防抖时必须对登记的路径逐个裁决——真实改动不得被误杀（否则只能等轮询兜底）。
        // 仅首轮注入（拖出「进行中」窗口），后续轮走真实引擎完成复制。
        var db = DbPath();
        var started = 0;
        var firstStarted = new ManualResetEventSlim();
        using var runner = new SyncTaskRunner(
            Config(SyncMode.Bidirectional, _local, _remote, debounceMs: 200, pollIntervalSec: 3600), db,
            passOverride: options =>
            {
                if (Interlocked.Increment(ref started) == 1)
                {
                    firstStarted.Set();       // 首轮已进入「进行中」窗口
                    Thread.Sleep(300);        // 首轮拖长，覆盖用户写入的时点
                    return new SyncPassResult(0, 0, 0, 0, [], []);
                }
                var store = new SqliteStateStore(db);
                try
                {
                    return SyncPass.Run(SyncMode.Bidirectional, _local, _remote, store, ExcludeMatcher.None, options);
                }
                finally { store.Dispose(); }
            });
        runner.Start();
        Assert.True(firstStarted.Wait(10_000), "首轮开始");
        File.WriteAllText(L("mid-pass.txt"), "written during pass 1");   // 通道进行中的真实改动

        Assert.True(WaitUntil(() => File.Exists(R("mid-pass.txt")), timeoutMs: 5000),
            "进行中的真实改动应在收尾+防抖后照常同步");
    }

    [Fact]
    public void 启动即跑首轮_存量文件落位()
    {
        File.WriteAllText(L("a.txt"), "A");
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());

        runner.Start();

        Assert.True(WaitUntil(() => File.Exists(R("a.txt"))), "启动首轮应把本地存量文件同步到远程");
        Assert.Equal("A", File.ReadAllText(R("a.txt")));
    }

    [Fact]
    public void 双向_本地新建_防抖后实时同步远程()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "等待首轮完成");

        File.WriteAllText(L("new-local.txt"), "hello");

        Assert.True(WaitUntil(() => File.Exists(R("new-local.txt"))), "本地新建应在防抖后同步到远程");
    }

    [Fact]
    public void 双向_远程新建_实时同步本地()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(R("new-remote.txt"), "world");

        Assert.True(WaitUntil(() => File.Exists(L("new-remote.txt"))), "远程新建应同步到本地");
    }

    [Fact]
    public void 轮询兜底_无变更通知也能发现远程新文件()
    {
        // pollIntervalSec 最小为 1s：watcher 事件不可靠（如网盘映射盘符）时由轮询保证最终同步
        using var runner = new SyncTaskRunner(Config(SyncMode.ToLocal, _local, _remote, pollIntervalSec: 1), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(R("poll-pickup.txt"), "polled");

        Assert.True(WaitUntil(() => File.Exists(L("poll-pickup.txt")), timeoutMs: 15000), "轮询应发现远程新文件并同步到本地");
    }

    [Fact]
    public void 暂停时变动不触发同步_恢复后TriggerNow补上()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        runner.Pause();
        File.WriteAllText(L("while-paused.txt"), "x");
        Thread.Sleep(1000);
        Assert.False(File.Exists(R("while-paused.txt")));

        runner.Resume();
        runner.TriggerNow();

        Assert.True(WaitUntil(() => File.Exists(R("while-paused.txt"))), "恢复并手动触发后应补同步");
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "补同步完成后应回到空闲");
    }

    [Fact]
    public void 被占用文件进重试队列_解锁后自动补拷()
    {
        var src = L("locked.txt");
        File.WriteAllText(src, "data");
        // 自定义快速重试节奏，测试不用等默认的 5s
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote),
            DbPath(), retryDelays: [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(300)]);
        using (var lockStream = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "首轮应完成（失败动作不阻塞通道）");
            Assert.False(File.Exists(R("locked.txt")), "被占用文件不应被同步");
        }   // 解锁

        Assert.True(WaitUntil(() => File.Exists(R("locked.txt")), timeoutMs: 15000), "解锁后重试队列应补拷成功");
    }

    [Fact]
    public void 冲突副本产生时_通道完成后状态可查询()
    {
        var t = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("c.txt"), "local");
        File.SetLastWriteTimeUtc(L("c.txt"), t);
        File.WriteAllText(R("c.txt"), "remote");
        File.SetLastWriteTimeUtc(R("c.txt"), t.AddHours(-1));

        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        int maxConflicts = 0;
        runner.PassCompleted += (_, e) => maxConflicts = Math.Max(maxConflicts, e.Summary.Conflicts);
        runner.Start();

        Assert.True(WaitUntil(() => Directory.GetFiles(_remote, "c.conflict-*.txt").Length == 1),
            "远程应产生冲突副本");
        Assert.True(WaitUntil(() => maxConflicts >= 1), "通道摘要应反映冲突");
    }

    [Fact]
    public void 停止后不再响应文件变动()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath());
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        runner.Stop();
        File.WriteAllText(L("after-stop.txt"), "x");
        Thread.Sleep(1000);

        Assert.False(File.Exists(R("after-stop.txt")));
    }

    // ---------- v1.5.0 P0-1：停止取消进行中的通道 ----------

    [Fact]
    public void 停止时进行中的通道被取消_Stop快速返回_不置错误()
    {
        // passOverride 模拟一条长通道（120 万级首轮）：阻塞在取消令牌上，直到 Stop 触发取消才返回。
        // 未取消时该通道会阻塞 30s —— Stop 的 Join(10s) 必然超时，本测试以耗时区分新旧行为。
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath(),
            passOverride: options =>
            {
                options.Cancel.WaitHandle.WaitOne(30_000);
                throw new OperationCanceledException(options.Cancel);
            });
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Syncing), "通道应已开始");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        runner.Stop();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8),
            $"Stop 应取消进行中的通道快速返回，实际耗时 {sw.Elapsed.TotalSeconds:F1}s");
        Assert.Equal(SyncTaskState.Idle, runner.Status.State);
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));
    }

    [Fact]
    public void 停止后通道循环线程退出_不再空转()
    {
        // PassLoop 原先在 _running=false 后会无限空转（每秒重入锁直到进程退出），每个停止过的任务烧一个核
        System.Threading.Thread? loopThread = null;
        var seen = new ManualResetEventSlim(false);
        using var runner = new SyncTaskRunner(Config(SyncMode.Bidirectional, _local, _remote), DbPath(),
            passOverride: _ =>
            {
                loopThread = Thread.CurrentThread;
                seen.Set();
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();
        Assert.True(seen.Wait(10_000), "通道应已开始");

        runner.Stop();

        Assert.True(WaitUntil(() => loopThread is not null && !loopThread.IsAlive, timeoutMs: 5000),
            "停止后通道循环线程应退出，而非空转直到进程退出");
    }

    // ---------- v1.5.0 P0-3：轮询相位重置 ----------

    [Fact]
    public void 长通道结束后_下一轮轮询至少空出一个完整间隔()
    {
        // 占空比缺陷：轮询计时器周期性置位 _pollDue，通道耗时超过轮询间隔时旗标在通道结束时恒为真
        // → 下一轮紧贴着开跑 → 120 万级任务 100% 时间在扫描，网络盘持续高负载（v1.5.0 评估 P0-3）
        var passStarts = new List<DateTime>();
        var passEnds = new List<DateTime>();
        var gate = new object();
        var firstPassDone = new ManualResetEventSlim(false);
        using var runner = new SyncTaskRunner(
            Config(SyncMode.Bidirectional, _local, _remote, pollIntervalSec: 1), DbPath(),
            passOverride: _ =>
            {
                lock (gate) passStarts.Add(DateTime.UtcNow);
                if (passStarts.Count == 1)
                {
                    Thread.Sleep(2500);   // 模拟长通道：首轮耗时超过 1s 轮询间隔
                    lock (gate) passEnds.Add(DateTime.UtcNow);
                    firstPassDone.Set();
                }
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();
        Assert.True(firstPassDone.Wait(20_000), "首轮长通道应完成");

        Assert.True(WaitUntil(() => { lock (gate) return passStarts.Count >= 2; }, timeoutMs: 10_000),
            "轮询最终应触发第二轮");

        DateTime gapStart, nextStart;
        lock (gate)
        {
            gapStart = passEnds[0];
            nextStart = passStarts[1];
        }
        Assert.True(nextStart - gapStart >= TimeSpan.FromMilliseconds(800),
            $"长通道结束后应至少空出一个轮询间隔（≥0.8s），实际间隔 {(nextStart - gapStart).TotalMilliseconds:F0}ms");
    }

    // ---------- v1.7.5：扫描错误（读不出来的目录）不阻塞同步 ----------

    private sealed class CollectingLogger : ISyncLogger
    {
        public readonly List<string> Lines = [];

        public void Info(string message) => Lines.Add("INFO " + message);
        public void Warn(string message) => Lines.Add("WARN " + message);
        public void Error(string message) => Lines.Add("ERROR " + message);
    }

    /// <summary>现场（v1.7.4）：一个目录读不出来 → 通道异常 → Error 状态 → 5 秒后从头重扫，一个文件都同步不了。
    /// 现在通道带着扫描错误正常完成：不置错误状态，读不出来的目录进清单与日志，并按既有退避节奏自动重试。</summary>
    [Fact]
    public void 通道带扫描错误完成_不置错误状态_清单与日志上行_并进重试节奏()
    {
        var log = new CollectingLogger();
        var passes = 0;
        var scanError = new ScanError("vault", OnLocalSide: false, Reason: @"没有访问权限：D:\vault");
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath(), log,
            retryDelays: [TimeSpan.FromHours(1)],   // 重试定时器只验证「已武装」（提示文案），不等它触发
            passOverride: _ =>
            {
                Interlocked.Increment(ref passes);
                return new SyncPassResult(1, 0, 0, 0, [], ["复制 new.txt"]) { ScanErrors = [scanError] };
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle && runner.Status.LastPassAtUtc is not null),
            "带扫描错误的通道应正常完成（不置错误状态）");

        var status = runner.Status;
        Assert.Equal(SyncTaskState.Idle, status.State);
        Assert.Null(status.LastError);
        Assert.Equal(1, status.LastSummary!.Failed);                     // 待重试计数含扫描错误 → 任务行橙色「1 项待重试」
        Assert.Equal(scanError, Assert.Single(status.Live!.ScanErrors));  // 清单上行给详情面板
        Assert.Contains("自动重试", status.Live.NextRetryHint);            // 已进入重试节奏
        Assert.Equal(1, Volatile.Read(ref passes));                        // 没有反复重扫
        Assert.Contains(log.Lines, l => l.StartsWith("WARN") && l.Contains("1 个目录读不了"));
        Assert.Contains(log.Lines, l => l.StartsWith("WARN") && l.Contains("远程") && l.Contains("vault") && l.Contains(@"D:\vault"));
        Assert.DoesNotContain(log.Lines, l => l.StartsWith("ERROR"));     // 不再是「通道异常」
    }

    /// <summary>v1.9：哈希/内容裁决暂时读不了的文件（被占用等）此前只写文件日志——任务行永远
    /// 绿箭、界面零提示，也不触发退避（监听可用时最迟要等约 5 分钟对账）。现在：清单上行红框、
    /// 待重试计数计入、按既有退避武装重试（全量重判，它们不在失败/目录清单里）。</summary>
    [Fact]
    public void 暂时读不了的文件_上行红框与待重试计数_并武装退避()
    {
        var log = new CollectingLogger();
        var passes = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath(), log,
            retryDelays: [TimeSpan.FromHours(1)],   // 只验证「已武装」，不等它触发
            passOverride: _ =>
            {
                Interlocked.Increment(ref passes);
                return new SyncPassResult(0, 0, 0, 0, [], []) { UnknownFiles = ["占用中.docx", "被锁.bin"] };
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.Live is { UnknownFiles.Count: 2 }), "未知文件清单应上行详情面板");
        var status = runner.Status;
        Assert.Equal(SyncTaskState.Idle, status.State);
        Assert.Null(status.LastError);
        Assert.Equal(2, status.LastSummary!.Failed);                      // 待重试计数含未知文件 → 任务行橙色
        Assert.Contains("自动重试", status.Live!.NextRetryHint);           // 已武装退避
        Assert.Equal(1, Volatile.Read(ref passes));                        // 没有立即重扫
        Assert.Contains(log.Lines, l => l.StartsWith("WARN") && l.Contains("2 个文件暂时读不了"));
        Assert.DoesNotContain(log.Lines, l => l.StartsWith("ERROR"));
    }

    /// <summary>v1.9：未知文件在后续轮次恢复可读（占用释放）后，红框清单与待重试计数清零。</summary>
    [Fact]
    public void 暂时读不了的文件在后续轮次解决后_清单与待重试计数清零()
    {
        var passCount = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(150)],
            passOverride: _ => Interlocked.Increment(ref passCount) == 1
                ? new SyncPassResult(0, 0, 0, 0, [], []) { UnknownFiles = ["占用中.docx"] }
                : new SyncPassResult(0, 0, 0, 0, [], []));
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.LastSummary?.Failed == 1 && runner.Status.Live is { UnknownFiles.Count: 1 }),
            "首轮：未知文件应上行并计入待重试");
        Assert.True(WaitUntil(() =>
                runner.Status.LastSummary?.Failed == 0 && runner.Status.Live is { UnknownFiles.Count: 0 },
            timeoutMs: 8000),
            "恢复后的重试轮应清零待重试计数与清单");
    }

    /// <summary>目录恢复可读后的重试轮往往没有任何动作（空轮）。空轮不得把「待重试」标记与清单留在界面上——
    /// 已解决的问题一直挂着，用户分不清哪些还没处理。</summary>
    [Fact]
    public void 扫描错误在后续轮次解决后_清单与待重试标记清零_哪怕那一轮没有任何动作()
    {
        var passCount = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(150)],
            passOverride: _ => Interlocked.Increment(ref passCount) == 1
                ? new SyncPassResult(0, 0, 0, 0, [], []) { ScanErrors = [new ScanError("vault", false, "网络错误")] }
                : new SyncPassResult(0, 0, 0, 0, [], []));
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.LastSummary?.Failed == 1 && runner.Status.Live is { ScanErrors.Count: 1 }),
            "首轮：扫描错误应上行");

        Assert.True(WaitUntil(() => Volatile.Read(ref passCount) >= 2), "退避后应自动重试");
        Assert.True(WaitUntil(() => runner.Status.LastSummary?.Failed == 0), "空轮解决后待重试计数应清零");
        Assert.Empty(runner.Status.Live!.ScanErrors);
    }

    /// <summary>真实引擎端到端：远程有目录读不出来，本地其余文件必须照常落到远程（旧实现整轮作废，一个都过不去）；
    /// 目录恢复可读后，退避重试自动把落下的补齐。</summary>
    [Fact]
    public void 真实引擎_远程目录读不出来_其余文件照常同步_目录恢复后自动补齐()
    {
        Directory.CreateDirectory(R("locked"));
        File.WriteAllText(L("new.txt"), "new");
        Directory.CreateDirectory(L("locked"));
        File.WriteAllText(L("locked/x.txt"), "x");
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(300)]);
        var deny = AclDeny.List(R("locked"));
        try
        {
            runner.Start();

            Assert.True(WaitUntil(() => File.Exists(R("new.txt")), timeoutMs: 15000),
                "远程有目录读不出来，其余文件也必须照常同步");
            Assert.True(WaitUntil(() => runner.Status.Live is { ScanErrors.Count: 1 }), "读不出来的目录应进清单");
        }
        finally
        {
            deny.Dispose();   // 目录恢复可读
        }

        Assert.True(WaitUntil(() => File.Exists(R("locked/x.txt")), timeoutMs: 15000), "目录恢复后自动重试应补齐");
        Assert.True(WaitUntil(() => runner.Status.Live is { ScanErrors.Count: 0 }), "补齐后清单应清空");
    }

    // ---------- v1.7.5 增量复查：等待目录恢复期间不再整树重扫 ----------

    /// <summary>核心断言：目录持续读不了时，退避重试只做毫秒级复查（不动 passOverride 里的全量通道），
    /// 不再每 5秒→15秒→45秒 把整棵树重扫一遍。</summary>
    [Fact]
    public void 重试只复查读不出来的目录_等待期间不再整树重扫()
    {
        Directory.CreateDirectory(R("locked"));
        using var deny = AclDeny.List(R("locked"));
        var passes = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)],
            passOverride: _ =>
            {
                Interlocked.Increment(ref passes);
                return new SyncPassResult(0, 0, 0, 0, [], []) { ScanErrors = [new ScanError("locked", false, "读不了")] };
            });
        try
        {
            runner.Start();

            Assert.True(WaitUntil(() => runner.Status.Live is { ScanErrors.Count: 1 }), "首轮应报告读不出来的目录");
            Assert.True(WaitUntil(() => runner.Status.Live?.LastLog is { Count: > 0 } logs && logs.Any(l => l.Contains("复查"))),
                "重试应走增量复查（而不是整树重扫）");

            Thread.Sleep(700);   // 再等几个复查节拍（200ms 退避）
            // 等待期间零全量通道——「不再从头重扫」的核心断言
            Assert.True(Volatile.Read(ref passes) == 1, $"等待期间跑了 {Volatile.Read(ref passes)} 轮全量通道（应为 1）");
            Assert.Equal(1, runner.Status.Live!.ScanErrors.Count);   // 待处理清单仍在，原因已刷新
        }
        finally
        {
            deny.Dispose();
        }
    }

    /// <summary>复查发现目录恢复可读（或已被删除）→ 立即接一轮全量通道补齐，待处理清单清空。</summary>
    [Fact]
    public void 复查发现目录恢复后_立即接一轮全量并清掉待重试()
    {
        Directory.CreateDirectory(R("locked"));
        var deny = AclDeny.List(R("locked"));
        var passes = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null, retryDelays: [TimeSpan.FromMilliseconds(200)],
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref passes);
                return n == 1
                    ? new SyncPassResult(0, 0, 0, 0, [], []) { ScanErrors = [new ScanError("locked", false, "读不了")] }
                    : new SyncPassResult(0, 0, 0, 0, [], []);   // 恢复后的全量通道：一切正常
            });
        try
        {
            runner.Start();
            Assert.True(WaitUntil(() => runner.Status.Live is { ScanErrors.Count: 1 }), "首轮应报告读不出来的目录");
        }
        finally
        {
            deny.Dispose();   // 目录恢复可读
        }

        Assert.True(WaitUntil(() => Volatile.Read(ref passes) >= 2, timeoutMs: 8000), "恢复后应立即接一轮全量通道");
        Assert.True(WaitUntil(() => runner.Status.Live is { ScanErrors.Count: 0 }, timeoutMs: 8000), "全量完成后待处理清单应清空");
    }

    /// <summary>「重新扫描同步」/「立即同步」是用户显式要求完整重跑：即使有待复查目录也走全量通道。</summary>
    [Fact]
    public void 手动立即同步_有待复查目录时仍走全量通道()
    {
        Directory.CreateDirectory(R("locked"));
        using var deny = AclDeny.List(R("locked"));
        var passes = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null, retryDelays: [TimeSpan.FromHours(1)],   // 自动重试不参与：只验证手动触发
            passOverride: _ =>
            {
                Interlocked.Increment(ref passes);
                return new SyncPassResult(0, 0, 0, 0, [], []) { ScanErrors = [new ScanError("locked", false, "读不了")] };
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.Live is { ScanErrors.Count: 1 }), "首轮应报告读不出来的目录");
        Assert.Equal(1, Volatile.Read(ref passes));

        runner.TriggerNow();   // 「重新扫描同步」按钮走的就是这条路径

        Assert.True(WaitUntil(() => Volatile.Read(ref passes) == 2, timeoutMs: 3000), "手动触发必须走全量通道");
    }

    /// <summary>增量复查的准入条件（纯函数锁定）：重试只为扫描错误而武装、且没有失败动作——
    /// 有失败动作时走定点重试；根目录不可达等通道级错误武装的重试也必须全量。</summary>
    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(1, 0, true, true)]
    [InlineData(3, 0, true, true)]
    [InlineData(1, 2, true, false)]    // 还有失败动作待重试：定点重试/全量，不做复查
    [InlineData(1, 0, false, false)]   // 重试是通道级错误（根目录不可达等）武装的：全量
    [InlineData(0, 0, true, false)]    // 没有待复查目录：无从复查
    public void 增量复查条件_仅当重试只为扫描错误且无失败动作(int pendingDirs, int failures, bool armedScanOnly, bool expected)
        => Assert.Equal(expected, SyncTaskRunner.ShouldProbeRetry(pendingDirs, failures, armedScanOnly));

    // ---------- v1.7.6 定点重试：失败动作只重判那些路径，不再整树重扫 ----------

    /// <summary>定点重试的准入条件（纯函数锁定）：为失败动作武装、有失败动作、数量在上限内、不含改名。</summary>
    [Theory]
    [InlineData(0, false, true, false)]     // 没有失败动作：无从定点
    [InlineData(1, false, true, true)]
    [InlineData(SyncTaskRunner.MaxTargetedRetryPaths, false, true, true)]
    [InlineData(SyncTaskRunner.MaxTargetedRetryPaths + 1, false, true, false)]   // 超上限：全量
    [InlineData(1, true, true, false)]      // 含改名失败：配对需要整树视角，全量
    [InlineData(1, false, false, false)]    // 通道级错误（根目录不可达等）武装：全量
    public void 定点重试条件_为失败动作武装且不含改名且不超上限(int failedCount, bool rename, bool armed, bool expected)
        => Assert.Equal(expected, SyncTaskRunner.ShouldRetryTargeted(failedCount, rename, armed));

    /// <summary>核心集成：首轮全量通道留下一个复制失败 → 退避到点走定点重试（真实 RetryFailed，
    /// 不再整树重扫），文件补齐、待重试清零、全量通道次数不增加。全量通道是计数桩（不真拷文件），
    /// locked.txt 只有定点重试能补上——它出现即证明走了定点通道。</summary>
    [Fact]
    public void 失败动作_退避到点走定点重试_文件补齐且不再整树全量()
    {
        var mtime = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(L("locked.txt"), "v1");
        File.SetLastWriteTimeUtc(L("locked.txt"), mtime);
        var fullPasses = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(400)],
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref fullPasses);
                // 首轮全量通道把 locked.txt 记成失败（被占用的现场）；之后的全量照常空手而归
                return n == 1
                    ? new SyncPassResult(0, 0, 0, 0,
                        [new FailedAction(new ActionItem(ActionKind.CopyToRemote, "locked.txt",
                            new FileEntry("locked.txt", 2, mtime, IsDir: false)), "文件正被其他程序占用")], [])
                    : new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.LastSummary is { Failed: 1 }), "首轮应留下 1 个失败动作");
        // 定点重试（真实 RetryFailed）：核实两端 → 本地有、远程无、基线无 → 复制补齐
        Assert.True(WaitUntil(() => File.Exists(R("locked.txt")), timeoutMs: 8000), "定点重试应补齐失败文件");
        Assert.True(WaitUntil(() => runner.Status.LastSummary is { Failed: 0 }, timeoutMs: 8000), "成功后待重试应清零");
        Assert.True(WaitUntil(() => Volatile.Read(ref fullPasses) == 1 && runner.Status.State != SyncTaskState.Syncing,
            timeoutMs: 3000), "重试必须走定点通道，不得再跑全量");
    }

    /// <summary>改名失败不在定点准入内（配对需要整树视角）：重试回退全量通道，定点通道零调用。</summary>
    [Fact]
    public void 改名失败_重试回退全量通道_定点通道不参与()
    {
        var fullPasses = 0;
        var targetedPasses = 0;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(300)],
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref fullPasses);
                return n == 1
                    ? new SyncPassResult(0, 0, 0, 0,
                        [new FailedAction(new ActionItem(ActionKind.RenameRemote, "old.txt",
                            new FileEntry("old.txt", 2, DateTime.UtcNow, IsDir: false), ToPath: "new.txt"), "重命名源不存在")], [])
                    : new SyncPassResult(0, 0, 0, 0, [], []);
            },
            retryOverride: (_, _, _) =>
            {
                Interlocked.Increment(ref targetedPasses);
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.LastSummary is { Failed: 1 }), "首轮应留下改名失败");
        Assert.True(WaitUntil(() => Volatile.Read(ref fullPasses) >= 2, timeoutMs: 8000), "改名失败的重试应回退全量通道");
        Assert.True(WaitUntil(() => runner.Status.State != SyncTaskState.Syncing, timeoutMs: 3000));
        Assert.Equal(0, Volatile.Read(ref targetedPasses));   // 定点通道不参与
    }

    /// <summary>失败动作超过上限：定点准入关闭，重试走全量通道（失败风暴=批量语义问题，全量比对是权威口径）。</summary>
    [Fact]
    public void 失败动作超上限_重试回退全量通道()
    {
        var fullPasses = 0;
        var targetedPasses = 0;
        var mtime = DateTime.UtcNow;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(300)],
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref fullPasses);
                if (n != 1) return new SyncPassResult(0, 0, 0, 0, [], []);
                var failures = Enumerable.Range(0, SyncTaskRunner.MaxTargetedRetryPaths + 1)
                    .Select(i => new FailedAction(
                        new ActionItem(ActionKind.CopyToRemote, $"f{i}.txt",
                            new FileEntry($"f{i}.txt", 1, mtime, IsDir: false)), "占用"))
                    .ToList();
                return new SyncPassResult(0, 0, 0, 0, failures, []);
            },
            retryOverride: (_, _, _) =>
            {
                Interlocked.Increment(ref targetedPasses);
                return new SyncPassResult(0, 0, 0, 0, [], []);
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.LastSummary is { Failed: SyncTaskRunner.MaxTargetedRetryPaths + 1 }),
            "首轮应留下超上限的失败动作");
        Assert.True(WaitUntil(() => Volatile.Read(ref fullPasses) >= 2, timeoutMs: 8000), "超上限的重试应回退全量通道");
        Assert.True(WaitUntil(() => runner.Status.State != SyncTaskState.Syncing, timeoutMs: 3000));
        Assert.Equal(0, Volatile.Read(ref targetedPasses));   // 定点通道不参与
    }

    /// <summary>定点重试无法解决时：失败留在队列、读不出来的目录清单原样保留，继续按退避节奏武装。</summary>
    [Fact]
    public void 定点重试仍有失败_清单保留并继续退避()
    {
        var fullPasses = 0;
        var targetedPasses = 0;
        var mtime = DateTime.UtcNow;
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote, debounceMs: 100, pollIntervalSec: 3600),
            DbPath(), null,
            retryDelays: [TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(5000)],
            passOverride: _ =>
            {
                var n = Interlocked.Increment(ref fullPasses);
                return n == 1
                    ? new SyncPassResult(0, 0, 0, 0,
                        [new FailedAction(new ActionItem(ActionKind.CopyToRemote, "stuck.txt",
                            new FileEntry("stuck.txt", 2, mtime, IsDir: false)), "文件正被其他程序占用")],
                        [])
                    { ScanErrors = [new ScanError("locked", OnLocalSide: false, "读不了")] }
                    : new SyncPassResult(0, 0, 0, 0, [], []);
            },
            retryOverride: (options, failed, scanErrors) =>
            {
                Interlocked.Increment(ref targetedPasses);
                // 模拟「仍读不到现状」：失败原样带回（带进度事件，与真实 RetryFailed 同一渠道）+ 目录清单带回
                options.Progress?.Report(new SyncPassProgress(SyncProgressPhase.Execute,
                    Total: failed.Count, Done: failed.Count, Current: failed[0].Action.RelPath,
                    LogLine: $"{failed[0].Action.RelPath} — 仍无法确认该路径的现状", Failure: failed[0]));
                return new SyncPassResult(0, 0, 0, 0,
                    [new FailedAction(failed[0].Action, "仍无法确认该路径的现状：…，本轮未动")], [])
                { ScanErrors = scanErrors };
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.LastSummary is { Failed: 2 }), "首轮应留下失败动作与读不出的目录");
        Assert.True(WaitUntil(() => runner.Status.Live is { Failures.Count: 1, ScanErrors.Count: 1 }, timeoutMs: 8000),
            "定点重试后失败与目录清单都应保留");
        Assert.Equal(1, Volatile.Read(ref targetedPasses));
        Assert.Equal(1, Volatile.Read(ref fullPasses));   // 未回退全量
        Assert.False(string.IsNullOrEmpty(runner.Status.Live!.NextRetryHint));   // 继续按退避武装
    }

    /// <summary>v1.8.1：复查通道此前只接取消异常，白名单外的文件系统异常会杀死 PassLoop
    /// 后台线程（.NET 后台线程未处理异常=进程终止，托盘直接消失且不留日志）。兜底必须与
    /// 全量/定点通道对齐：置错误状态、按退避继续，线程绝不允许带着未处理异常死亡。</summary>
    [Fact]
    public void 复查通道抛出非取消异常_置错误状态并按退避继续_不杀死线程()
    {
        var log = new CollectingLogger();
        var probes = 0;
        var scanError = new ScanError("vault", OnLocalSide: false, Reason: "网络错误");
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath(), log,
            retryDelays: [TimeSpan.FromMilliseconds(150)],   // 短退避：让复查尽快到期
            passOverride: _ => new SyncPassResult(0, 0, 0, 0, [], []) { ScanErrors = [scanError] },
            probeOverride: (_, _) =>
            {
                Interlocked.Increment(ref probes);
                throw new InvalidOperationException("复查时遇到意外的文件系统错误");
            });
        runner.Start();

        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Error),
            "复查异常应置错误状态并按退避继续（而不是让通道线程死亡、进程崩溃）");
        Assert.True(WaitUntil(() => Volatile.Read(ref probes) >= 1), "复查入口应被走到");
        Assert.Contains(log.Lines, l => l.StartsWith("ERROR") && l.Contains("复查异常"));
        Assert.Contains("意外的文件系统错误", runner.Status.LastError);
        Assert.Contains("自动重试", runner.Status.Live!.NextRetryHint);   // 已重新武装退避
    }

    /// <summary>v1.8.1：托盘「全部立即同步」此前对暂停任务是静默空操作（TriggerNow 内部直接
    /// return），同一操作在主窗体却明确提示。TryTriggerNow 把「是否被接受」暴露给调用方。</summary>
    [Fact]
    public void TryTriggerNow_运行时接受_暂停与停止时拒绝()
    {
        using var runner = new SyncTaskRunner(Config(SyncMode.ToRemote, _local, _remote), DbPath());
        Assert.False(runner.TryTriggerNow(), "未启动（停止）状态必须拒绝");

        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));
        Assert.True(runner.TryTriggerNow(), "运行中必须接受");

        runner.Pause();
        Assert.False(runner.TryTriggerNow(), "暂停状态必须拒绝（托盘据此提示用户先恢复）");
    }
    // ---------- v1.9：历史配置接线到引擎（行为级——份数上限与开关必须真实生效） ----------

    [Fact]
    public void 历史份数上限_接线到引擎_超出份数的旧版被清理()
    {
        var dbPath = DbPath();   // 只取一次：DbPath() 每次调用生成新 GUID
        var cfg = Config(SyncMode.ToRemote, _local, _remote) with { HistoryMaxVersions = 2 };
        using var runner = new SyncTaskRunner(cfg, dbPath, null, retryDelays: [TimeSpan.FromHours(1)]);
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        var taskHistDir = Path.Combine(dbDir, "history", DataSys.Core.History.HistoryStore.HistoryDirName("t"));
        File.WriteAllText(L("doc.txt"), "v1");
        runner.Start();
        try
        {
            Assert.True(WaitUntil(() => File.Exists(R("doc.txt"))), "基线轮");
            Thread.Sleep(1200);   // 越过回声收尾窗口（既有测试同款：窗口内写入会被收尾裁决丢弃）
            File.WriteAllText(L("doc.txt"), "v2-longer");   // 改长度：同长度+2s 容差内会被判「未变」（既有陷阱）
            Assert.True(WaitUntil(() => File.ReadAllText(R("doc.txt")) == "v2-longer"), RunnerDiag(runner, "第 1 次覆盖"));
            File.WriteAllText(L("doc.txt"), "v3-even-longer");
            Assert.True(WaitUntil(() => File.ReadAllText(R("doc.txt")) == "v3-even-longer"), RunnerDiag(runner, "第 2 次覆盖"));
            File.WriteAllText(L("doc.txt"), "v4-longest-of-all");
            Assert.True(WaitUntil(() => File.ReadAllText(R("doc.txt")) == "v4-longest-of-all"), RunnerDiag(runner, "第 3 次覆盖"));

            Assert.True(WaitUntil(() => Directory.GetFiles(taskHistDir, "doc.*", SearchOption.AllDirectories).Length == 2,
                timeoutMs: 8000), $"份数上限应生效（保留 2 份）：实际 {Directory.GetFiles(taskHistDir, "doc.*", SearchOption.AllDirectories).Length} 份");
        }
        finally
        {
            runner.Stop();
        }
    }

    private static string RunnerDiag(SyncTaskRunner runner, string stage)
        => $"{stage} 未落位：state={runner.Status.State} lastError={runner.Status.LastError} " +
           $"failed={runner.Status.LastSummary?.Failed} log=[{string.Join(" | ", runner.Status.Live?.LastLog ?? [])}]";

    [Fact]
    public void 历史开关_关闭时覆盖不产生任何存档()
    {
        var dbPath = DbPath();
        var cfg = Config(SyncMode.ToRemote, _local, _remote) with { EnableHistory = false };
        using var runner = new SyncTaskRunner(cfg, dbPath, null, retryDelays: [TimeSpan.FromHours(1)]);
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        // %TEMP%\history 是所有 DbPath() 测试共享的（里面全是同类测试的遗留存档），
        // 断言用「前后快照对比」：只检测本测试运行期间有没有新增存档
        var histDir = Path.Combine(dbDir, "history");
        int HistCount() => Directory.Exists(histDir) ? Directory.GetFiles(histDir, "*", SearchOption.AllDirectories).Length : 0;
        var before = HistCount();
        File.WriteAllText(L("doc.txt"), "v1");
        runner.Start();
        try
        {
            Assert.True(WaitUntil(() => File.Exists(R("doc.txt"))), "基线轮");
            Thread.Sleep(1200);   // 越过回声收尾窗口（既有测试同款）
            File.WriteAllText(L("doc.txt"), "v2-longer");   // 改长度：同长度+2s 容差内会被判「未变」（既有陷阱）
            Assert.True(WaitUntil(() => File.ReadAllText(R("doc.txt")) == "v2-longer"), RunnerDiag(runner, "覆盖轮"));
            Thread.Sleep(800);
            Assert.True(HistCount() == before,
                $"历史开关关闭时不得产生任何存档（测试前 {before} 份，测试后 {HistCount()} 份）");
        }
        finally
        {
            runner.Stop();
        }
    }
}

/// <summary>v1.7.6 定点重试的补充集成（真实 RetryFailed 语义，独立类避免与计数接缝测试互相干扰）。</summary>
public class SyncRetryFailedTests : IDisposable
{
    private readonly string _local = Path.Combine(Path.GetTempPath(), $"datasync-rf-l-{Guid.NewGuid():N}");
    private readonly string _remote = Path.Combine(Path.GetTempPath(), $"datasync-rf-r-{Guid.NewGuid():N}");
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"datasync-rf-{Guid.NewGuid():N}.db");
    private readonly SqliteStateStore _store;

    public SyncRetryFailedTests()
    {
        Directory.CreateDirectory(_local);
        Directory.CreateDirectory(_remote);
        _store = new SqliteStateStore(_db);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_local, true); } catch { }
        try { Directory.Delete(_remote, true); } catch { }
        try { File.Delete(_db); } catch { }
    }

    private string L(string rel) => Path.Combine(_local, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_remote, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>失败路径两端都已删除：定点重试只清理该路径的基线遗留（单向模式目标端仍在 → 补删除传播）。</summary>
    [Fact]
    public void 定点重试_源端已删的目标端文件_补上删除传播并清基线()
    {
        File.WriteAllText(L("a.txt"), "v1");
        SyncPass.Run(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None);   // 基线 + 远程落位
        File.Delete(L("a.txt"));   // 源端删除；上一轮的删除动作假设被占用失败了

        var result = SyncPass.RetryFailed(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None,
            null,
            [new FailedAction(new ActionItem(ActionKind.DeleteRemote, "a.txt"), "文件正被其他程序占用")],
            []);

        Assert.Equal(1, result.Deleted);                       // 定点重判：源端删了 → 补删除
        Assert.False(File.Exists(R("a.txt")));
        Assert.False(_store.LoadBaseline().ContainsKey("a.txt"));
        Assert.Empty(result.Failures);
    }

    /// <summary>失败路径读不到现状（ACL 拒绝）：按「未知」保护——不动文件、基线不动，作为失败留在队列。</summary>
    [Fact]
    public void 定点重试_读不到现状的路径_按未知保护不产生动作()
    {
        File.WriteAllText(L("a.txt"), "v1");
        SyncPass.Run(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None);
        File.WriteAllText(L("a.txt"), "v2-new-content");   // 源端改了，上一轮复制失败

        using var deny = AclDeny.List(_local);   // 本地整根拒绝：现状核实失败
        try
        {
            var result = SyncPass.RetryFailed(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None,
                null,
                [new FailedAction(new ActionItem(ActionKind.CopyToRemote, "a.txt",
                    new FileEntry("a.txt", 2, DateTime.UtcNow, IsDir: false)), "文件正被其他程序占用")],
                []);

            Assert.Equal(0, result.Copied + result.Deleted);
            Assert.Single(result.Failures);                    // 留在重试队列
            Assert.Contains("现状", result.Failures[0].Reason);
            Assert.Equal("v1", File.ReadAllText(R("a.txt")));  // 未知内容不外传
            Assert.True(_store.LoadBaseline().ContainsKey("a.txt"));   // 基线不动
            Assert.Contains(result.LogEntries, l => l.Contains("读不到现状"));
        }
        finally
        {
            deny.Dispose();
        }
    }

    /// <summary>上轮读不出来的目录原样带回：目录复查按原有节奏继续，不被定点重试吞掉。</summary>
    [Fact]
    public void 定点重试_带回上轮读不出来的目录()
    {
        File.WriteAllText(L("a.txt"), "v1");
        SyncPass.Run(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None);
        File.Delete(L("a.txt"));

        var result = SyncPass.RetryFailed(SyncMode.ToRemote, _local, _remote, _store, ExcludeMatcher.None,
            null,
            [new FailedAction(new ActionItem(ActionKind.DeleteRemote, "a.txt"), "占用")],
            [new ScanError("locked", OnLocalSide: false, "读不了")]);

        Assert.Single(result.ScanErrors);
        Assert.Equal("locked", result.ScanErrors[0].RelPath);
    }

    /// <summary>StatPath 区分「确认不存在」与「读不到」：缺失路径返回空条目（不报错），供定点重判。</summary>
    [Fact]
    public void StatPath_缺失路径与目录与文件_口径正确()
    {
        File.WriteAllText(L("file.txt"), "12345");
        Directory.CreateDirectory(L("dir"));

        var (file, fileErr) = SyncPass.StatPath(_local, "file.txt");
        Assert.Null(fileErr);
        Assert.False(file!.IsDir);
        Assert.Equal(5, file.Size);

        var (dir, dirErr) = SyncPass.StatPath(_local, "dir");
        Assert.Null(dirErr);
        Assert.True(dir!.IsDir);

        var (gone, goneErr) = SyncPass.StatPath(_local, "nope.txt");
        Assert.Null(goneErr);
        Assert.Null(gone);
    }

    /// <summary>v1.7.6（P1 防抖最大等待）：持续写入不再饿死触发——写入间隔小于防抖期时，
    /// 最大等待到点也要触发一轮（旧实现每个事件都重置静默期，只能等周期对账）。</summary>
    [Fact]
    public async Task 持续写入_防抖最大等待到点_触发同步()
    {
        var passes = 0;
        using var runner = new SyncTaskRunner(
            new SyncTaskConfig("t", SyncMode.ToRemote, _local, _remote)
            {
                DebounceMs = 1000,
                PollIntervalSec = 3600,
            },
            Path.Combine(Path.GetTempPath(), $"datasync-rf-{Guid.NewGuid():N}.db"), null,
            retryDelays: [TimeSpan.FromHours(1)],
            passOverride: _ =>
            {
                Interlocked.Increment(ref passes);
                return new SyncPassResult(0, 0, 0, 0, [], []);
            })
        { MaxDebounceWait = TimeSpan.FromSeconds(2) };
        runner.Start();
        var baseline = Volatile.Read(ref passes);   // 启动首轮

        // 持续写入：每 300ms 写一个新文件（间隔 < 防抖 1000ms；旧实现永远不会触发第二、三轮）
        for (var i = 0; i < 30 && Volatile.Read(ref passes) < baseline + 2; i++)
        {
            File.WriteAllText(Path.Combine(_local, $"live-{i}.txt"), "x");
            await Task.Delay(300);
        }

        Assert.True(Volatile.Read(ref passes) >= baseline + 2,
            $"持续写入期间防抖未在最大等待内触发（跑了 {Volatile.Read(ref passes) - baseline} 轮）");
    }
}
