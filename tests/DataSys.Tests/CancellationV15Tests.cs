using DataSys.Core;
using DataSys.Core.Exec;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Tests;

/// <summary>
/// v1.5.0 取消机制：CancellationToken 贯穿 扫描→比对→执行 三阶段。
/// 背景：停止/编辑任务（Orchestrator.Reload → Dispose → Stop）时旧通道无法中止，
/// 新任务通道与旧通道并发操作同一目录树（v1.5.0 评估 P0-1）。取消沿通道语义收尾：
/// 已完成的动作保持落位与基线一致，未开始的动作不再执行，不算失败不进重试。
/// </summary>
[Collection("ui-serial")]
public class CancellationV15Tests : IDisposable
{
    private readonly string _local = TempDir("local");
    private readonly string _remote = TempDir("remote");
    private readonly string _db = TempFile("state.db");
    private readonly SqliteStateStore _store;

    public CancellationV15Tests()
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

    private static string TempDir(string tag) => Path.Combine(Path.GetTempPath(), $"datasync-cancel-{tag}-{Guid.NewGuid():N}");
    private static string TempFile(string name) => Path.Combine(Path.GetTempPath(), $"datasync-cancel-{Guid.NewGuid():N}-{name}");

    private string L(string rel) => Path.Combine(_local, rel.Replace('/', Path.DirectorySeparatorChar));
    private string R(string rel) => Path.Combine(_remote, rel.Replace('/', Path.DirectorySeparatorChar));

    private static FileEntry Entry(string rel, long size = 1, bool isDir = false)
        => new(rel, size, new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc), isDir);

    // ---------- 扫描阶段 ----------

    [Fact]
    public void 扫描中途取消_抛OperationCanceled_不再扫完全树()
    {
        for (var i = 0; i < 200; i++)
            File.WriteAllText(Path.Combine(_local, $"f{i:000}.txt"), "x");
        using var cts = new CancellationTokenSource();
        var scanned = 0;

        Assert.Throws<OperationCanceledException>(() =>
            TreeScanner.Scan(_local, ExcludeMatcher.None,
                onScanned: _ => { if (++scanned == 5) cts.Cancel(); },
                cancel: cts.Token));

        Assert.True(scanned < 200, $"取消后应尽快中止扫描，实际已扫 {scanned}/200");
    }

    // ---------- 通道整体 ----------

    [Fact]
    public void 通道取消令牌_扫描阶段即中止_抛OperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();   // 预先取消：通道应在扫描入口即中止
        File.WriteAllText(L("a.txt"), "a");

        Assert.Throws<OperationCanceledException>(() =>
            SyncPass.Run(SyncMode.Bidirectional, _local, _remote, _store, ExcludeMatcher.None,
                new SyncPassOptions { Cancel = cts.Token }));

        Assert.False(File.Exists(R("a.txt")), "被取消的通道不得执行任何复制");
    }

    // ---------- 执行阶段 ----------

    /// <summary>第一个动作上报进度时取消令牌（模拟 Stop 落在两个动作之间）。</summary>
    private sealed class CancelOnFirstProgress(CancellationTokenSource cts) : IProgress<SyncPassProgress>
    {
        public void Report(SyncPassProgress value) => cts.Cancel();
    }

    [Fact]
    public void 执行中途取消_未完成动作不落位_基线不留残条目_无临时文件残留()
    {
        // v1.7.4 起复制循环逐块检查取消令牌：取消落在第一个动作的复制过程中 → 该动作立即中止，
        // 不落位、不记基线、不留临时文件（旧契约「已开始的动作必须完成落位」随大文件可中断而让位——
        // 完整性不变式「落位与基线严格一致」仍然成立）；动作边界的精确断点见大批量契约测试。
        File.WriteAllText(L("one.txt"), "1");
        File.WriteAllText(L("two.txt"), "2");
        var actions = new[]
        {
            new ActionItem(ActionKind.CopyToRemote, "one.txt", Entry("one.txt", size: 5 * 1024 * 1024)),
            new ActionItem(ActionKind.CopyToRemote, "two.txt", Entry("two.txt", size: 5 * 1024 * 1024)),
        };
        using var cts = new CancellationTokenSource();

        Assert.Throws<OperationCanceledException>(() =>
            SyncExecutor.Execute(actions, _local, _remote, _store,
                new SyncPassOptions { Cancel = cts.Token, Progress = new CancelOnFirstProgress(cts) }));

        Assert.False(File.Exists(R("one.txt")), "被取消的动作不得落位（哪怕它已开始）");
        Assert.False(_store.LoadBaseline().ContainsKey("one.txt"), "未成功动作的基线不更新");
        Assert.False(File.Exists(R("two.txt")), "取消后第二个动作不得执行");
        Assert.Empty(Directory.GetFiles(_remote, "*datasync-tmp*", SearchOption.AllDirectories));
    }

    // ---------- v1.6.0 契约：基线批量提交后语义不变 ----------
    // 基线从逐动作提交改为缓冲批量落库（首轮百万文件 = 百万次事务的根治），
    // 本测试在重构前后都必须成立：取消发生在第 600 个动作完成后 → 基线恰好是这 600 个，
    // 未开始的动作一条不记（「只为成功动作更新基线」在批量粒度下依旧精确）。

    /// <summary>第 done 个动作完成时触发取消（模拟 Stop 落在大批量通道中段）。
    /// 只认带 LogLine 的完成事件：current 上报发生在动作边界检查之后，若在那里触发取消，
    /// 满负荷下边界与取消之间的时序窗口会让第 N+1 个动作完整执行（实测偶发 601），
    /// 契约断言「基线恰好等于已完成数」必须钉在确定性的完成事件上。</summary>
    private sealed class CancelAtDone(int targetDone, CancellationTokenSource cts) : IProgress<SyncPassProgress>
    {
        public void Report(SyncPassProgress value)
        {
            if (value.Phase == SyncProgressPhase.Execute && value.LogLine is not null && value.Done >= targetDone)
                cts.Cancel();
        }
    }

    [Fact]
    public void 大批量执行中途取消_基线恰好等于已完成动作()
    {
        // v1.5 精确契约的串行锁定：并发度=1 → 全串行，取消落在动作边界、基线恰好 600。
        SyncExecutor.ParallelCopyDegreeOverride = 1;
        try
        {
            const int total = 700, cancelAt = 600;
            var actions = new List<ActionItem>();
            for (var i = 0; i < total; i++)
            {
                File.WriteAllText(L($"f{i:000}.txt"), i.ToString());
                actions.Add(new ActionItem(ActionKind.CopyToRemote, $"f{i:000}.txt", Entry($"f{i:000}.txt")));
            }
            using var cts = new CancellationTokenSource();

            Assert.Throws<OperationCanceledException>(() =>
                SyncExecutor.Execute(actions, _local, _remote, _store,
                    new SyncPassOptions { Cancel = cts.Token, Progress = new CancelAtDone(cancelAt, cts) }));

            var baseline = _store.LoadBaseline();
            Assert.Equal(cancelAt, baseline.Count);
            for (var i = 0; i < cancelAt; i++)
                Assert.True(baseline.ContainsKey($"f{i:000}.txt"), $"已完成的第 {i} 个动作基线必须落库");
            for (var i = cancelAt; i < total; i++)
            {
                Assert.False(baseline.ContainsKey($"f{i:000}.txt"), $"未开始的第 {i} 个动作不得进基线");
                Assert.False(File.Exists(R($"f{i:000}.txt")), $"未开始的第 {i} 个动作不得落盘");
            }
        }
        finally
        {
            SyncExecutor.ParallelCopyDegreeOverride = null;
        }
    }

    [Fact]
    public void 并行段中途取消_已完成文件落位并记账_未开始的不再执行()
    {
        // v1.7.0 并行段取消契约：并行体内按完成数递增 done，取消在并行段中途生效——
        // 已完成文件落盘且基线一致（含取消瞬间在途的 ≤并发度-1 个），未开始的不再执行，无临时文件残留。
        SyncExecutor.ParallelCopyDegreeOverride = 4;
        try
        {
            const int total = 700, cancelAt = 600;
            var actions = new List<ActionItem>();
            for (var i = 0; i < total; i++)
            {
                File.WriteAllText(L($"f{i:000}.txt"), i.ToString());
                actions.Add(new ActionItem(ActionKind.CopyToRemote, $"f{i:000}.txt", Entry($"f{i:000}.txt")));
            }
            using var cts = new CancellationTokenSource();

            Assert.Throws<OperationCanceledException>(() =>
                SyncExecutor.Execute(actions, _local, _remote, _store,
                    new SyncPassOptions { Cancel = cts.Token, Progress = new CancelAtDone(cancelAt, cts) }));

            var landed = Directory.GetFiles(_remote, "f*.txt").Length;
            Assert.InRange(landed, cancelAt, cancelAt + 4);   // 取消瞬间在途的 ≤并发度 个会完成落位
            var baseline = _store.LoadBaseline();
            Assert.Equal(landed, baseline.Count);             // 落位与基线严格一致（只为成功动作记账）
            Assert.Empty(Directory.GetFiles(_remote, "*datasync-tmp*", SearchOption.AllDirectories));
        }
        finally
        {
            SyncExecutor.ParallelCopyDegreeOverride = null;
        }
    }
}
