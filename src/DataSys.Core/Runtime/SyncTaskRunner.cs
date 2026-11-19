using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Logging;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Core.Runtime;

/// <summary>
/// 单个同步任务的运行时：双端 FileSystemWatcher（防抖）+ 周期对账 + 失败退避重试，
/// 串行执行同步通道。根目录不可达时置 Error 并退避重试（重连恢复）。
/// </summary>
public sealed class SyncTaskRunner : IDisposable
{
    private static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(5)];

    private readonly SyncTaskConfig _config;
    private readonly SqliteStateStore _store;
    private readonly ExcludeMatcher _filter;
    private readonly History.HistoryStore _history;
    private readonly ISyncLogger _log;
    private readonly TimeSpan[] _retryDelays;
    private readonly Func<SyncPassOptions, SyncPassResult> _passRunner;

    private readonly object _gate = new();
    private bool _passRequested;
    private bool _pollDue;
    private bool _retryDue;
    private bool _running;
    private bool _paused;
    private int _retryIndex;
    private CancellationTokenSource? _passCts;   // 进行中通道的取消源（_gate 内读写）：Stop/Dispose 先取消再等待

    private Thread? _loop;
    private FileSystemWatcher? _localWatcher;
    private FileSystemWatcher? _remoteWatcher;
    private Timer? _debounceTimer;
    private Timer? _pollTimer;
    private Timer? _retryTimer;
    private Timer? _watcherRebuildTimer;

    public SyncTaskRunner(SyncTaskConfig config, string stateDbPath,
        ISyncLogger? logger = null, TimeSpan[]? retryDelays = null,
        Func<SyncPassOptions, SyncPassResult>? passOverride = null)
    {
        _config = config;
        _store = new SqliteStateStore(stateDbPath);
        _filter = new ExcludeMatcher(config.ExcludePatterns);
        _log = logger ?? new NullLogger();
        _retryDelays = retryDelays ?? DefaultRetryDelays;
        // 通道入口接缝：默认走真实 SyncPass.Run；测试注入以模拟长通道、验证取消语义
        _passRunner = passOverride ?? (options => SyncPass.Run(
            _config.Mode, _config.LocalPath, _config.RemotePath, _store, _filter, options));
        // 历史版本库与状态库同根（%APPDATA%\DataSys\state\history\任务名\…），测试亦随沙盒目录隔离
        _history = new History.HistoryStore(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stateDbPath))!, "history"),
            config.Name, config.HistoryMaxVersions, TimeSpan.FromDays(config.HistoryRetentionDays), _log);
        _status = new SyncTaskStatus(SyncTaskState.Idle, null, null);
    }

    /// <summary>任务名（来自配置）。</summary>
    public string Name => _config.Name;
    public SyncTaskConfig Config => _config;

    private SyncTaskStatus _status;
    private LiveProgress _live = LiveProgress.Empty;
    private readonly object _liveGate = new();
    private readonly List<string> _liveLog = [];
    private readonly List<Exec.FailedAction> _liveFailures = [];
    private string _nextRetryHint = "";
    private readonly List<SyncActionRecord> _actionHistory = [];   // 文件动作历史（新在前，上限 300）
    private Exec.CumulativeStats _totals = Exec.CumulativeStats.Empty;
    private string[] _affectedFiles = [];   // 上一轮成功写入/删除的对端路径：其 watcher 事件按回声忽略（Interlocked 原子替换）

    /// <summary>状态快照（组合实时进度）。状态与阶段在同一锁内发布/读取，UI 永远拿到一致的 (状态, 阶段) 组合，
    /// 不会出现「状态=空闲 但 阶段=扫描中」的自相矛盾。</summary>
    public SyncTaskStatus Status
    {
        get
        {
            lock (_liveGate)
            {
                return _status with { Live = _live };
            }
        }
    }

    public event EventHandler<PassCompletedEventArgs>? PassCompleted;

    // ---------- 生命周期 ----------

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _paused = false;
        }
        StartWatchers();
        // 防抖计时器：事件到达即重置静默期，静默期满触发一轮通道
        _debounceTimer = new Timer(_ => TriggerNow(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pollTimer = new Timer(_ => { lock (_gate) { _pollDue = true; Pulse(); } },
            null, TimeSpan.Zero, TimeSpan.FromSeconds(Math.Max(1, _config.PollIntervalSec)));
        _loop = new Thread(PassLoop) { IsBackground = true, Name = $"datasync-{_config.Name}" };
        _loop.Start();
        _log.Info($"任务启动：{_config.Name}（{_config.Mode}）本地={_config.LocalPath} 远程={_config.RemotePath}");
        TriggerNow();   // 启动即跑首轮对账
    }

    public void Stop()
    {
        Thread? loop;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            _passCts?.Cancel();   // 先取消进行中的通道：Join 才能快速返回，避免旧通道与新任务通道并发操作同一目录树
            Pulse();
            loop = _loop;
        }
        loop?.Join(TimeSpan.FromSeconds(10));
        TeardownTimersAndWatchers();
        SetState(SyncTaskState.Idle);
        _log.Info($"任务停止：{_config.Name}");
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (!_running) return;
            _paused = true;
        }
        SetState(SyncTaskState.Paused);
        _log.Info($"任务暂停：{_config.Name}");
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_running) return;
            _paused = false;
        }
        SetState(SyncTaskState.Idle);
        _log.Info($"任务恢复：{_config.Name}");
    }

    /// <summary>立即触发一轮通道（跳过防抖）。暂停状态下忽略。</summary>
    public void TriggerNow()
    {
        lock (_gate)
        {
            if (!_running || _paused) return;
            _passRequested = true;
            Pulse();
        }
    }

    public void Dispose()
    {
        Stop();
        _store.Dispose();
    }

    // ---------- 通道循环 ----------

    private void Pulse()
    {
        // 调用方须已持有 _gate
        Monitor.Pulse(_gate);
    }

    private void PassLoop()
    {
        while (true)
        {
            bool run;
            lock (_gate)
            {
                while (_running && !_passRequested && !_pollDue && !_retryDue)
                    Monitor.Wait(_gate, 500);
                if (!_running) return;   // 已停止：线程退出（原先此处会空转烧 CPU 直到进程退出）
                run = (_passRequested || _pollDue || _retryDue) && !_paused;
                _passRequested = _pollDue = _retryDue = false;
            }
            if (!run) continue;
            RunOnePass();
        }
    }

    private void RunOnePass()
    {
        // 通道开始快照：状态与阶段原子置位（Syncing + Scan 同帧发布）；日志/失败清单按「最近一轮」语义清空
        lock (_liveGate)
        {
            _liveLog.Clear();
            _liveFailures.Clear();
            _status = _status with { State = SyncTaskState.Syncing };
            _live = _live with
            {
                Phase = Exec.SyncProgressPhase.Scan,
                Failures = [],
                BytesDone = 0,
                PassStartedUtc = DateTime.UtcNow,
                PassEndedUtc = null,
                ScannedItems = 0,
                CurrentItem = null,
            };
        }
        _affectedFiles = [];   // 新通道开始：清空上一轮回声集合（新写入的路径由 FinishLive 记录）
        var result = new SyncPassResult(0, 0, 0, 0, [], [], []) { ConflictDetails = [], Actions = [] };
        CancellationTokenSource cts;
        lock (_gate)
        {
            cts = new CancellationTokenSource();
            _passCts = cts;   // Stop/Dispose 经此取消通道（_gate 内读写）
        }
        try
        {
            result = _passRunner(new SyncPassOptions
            {
                VerifyAfterCopy = _config.VerifyAfterCopy,
                History = _config.EnableHistory ? _history : null,
                Progress = new PassProgressReporter(this),
                Cancel = cts.Token,
            });
            var summary = SyncPassSummary.From(DateTime.UtcNow, result);
            CompletePass(SyncTaskState.Idle, summary, result);
            PassCompleted?.Invoke(this, new PassCompletedEventArgs(summary));

            if (result.Failures.Count > 0)
            {
                _log.Warn($"任务 {_config.Name}：{result.Failures.Count} 个动作失败，进入重试（第 {_retryIndex + 1} 次）");
                ArmRetry();
            }
            else
            {
                _retryIndex = 0;
                StopRetryTimer();
                _nextRetryHint = "";
            }
        }
        catch (OperationCanceledException)
        {
            // 通道被取消（Stop/Reload → Dispose）：静默收尾——不算失败、不置错误、不进重试；
            // 已完成动作的基线已在执行中落库，语义保持一致
            _log.Info($"任务 {_config.Name}：通道已取消（任务停止/重载）");
            CompletePass(SyncTaskState.Idle, null, result);
        }
        catch (DirectoryNotFoundException ex)
        {
            // 根目录不可达（断网/盘符掉线）：置 Error，退避重试等待恢复
            _log.Error($"任务 {_config.Name}：根目录不可达——{ex.Message}");
            CompletePass(SyncTaskState.Error, null, result);
            ArmRetry();
            RebuildWatchersLater();   // 路径恢复后重挂监听
        }
        catch (Exception ex)
        {
            _log.Error($"任务 {_config.Name}：通道异常——{ex.Message}");
            CompletePass(SyncTaskState.Error, null, result);
            ArmRetry();
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_passCts, cts)) _passCts = null;
            }
            cts.Dispose();
        }
        FinishLive(result);   // 本轮收尾：记录受影响路径抑制回声（live/状态已在 CompletePass 原子发布）
        ResetPollPhase();     // 轮询相位重置：下一轮对账从通道结束起等满一个完整间隔
    }

    /// <summary>
    /// 轮询相位重置。没有它，通道耗时超过轮询间隔时 _pollDue 恒为真，
    /// 下一轮紧贴着开跑 → 大目录任务 100% 占空比持续扫描（网络盘常驻高负载）。
    /// 先重置计时器（之后至少等满一个间隔），再丢弃通道运行期间已置位的旗标。
    /// </summary>
    private void ResetPollPhase()
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _config.PollIntervalSec));
        _pollTimer?.Change(interval, interval);
        lock (_gate)
        {
            _pollDue = false;
        }
    }

    // ---------- 监听 ----------

    private void StartWatchers()
    {
        TryStartWatcher(_config.LocalPath, ref _localWatcher);
        TryStartWatcher(_config.RemotePath, ref _remoteWatcher);
    }

    private void TryStartWatcher(string path, ref FileSystemWatcher? watcher)
    {
        try
        {
            if (!Directory.Exists(path))
                return;   // 恢复后由 RebuildWatchersLater 补挂
            watcher?.Dispose();
            watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Created += OnFsEvent;
            watcher.Changed += OnFsEvent;
            watcher.Deleted += OnFsEvent;
            watcher.Renamed += OnFsEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            // 监听挂不上（部分网盘映射盘符不支持）→ 靠周期对账兜底
            _log.Warn($"任务 {_config.Name}：无法监听 {path}（{ex.Message}），依赖轮询兜底");
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (IsEcho(e.FullPath)) return;   // 上一轮自己写入的路径：忽略回声
        // 防抖：每次事件把静默计时器往后推，静默期满触发一轮通道
        _debounceTimer?.Change(Math.Max(50, _config.DebounceMs), Timeout.Infinite);
    }

    /// <summary>事件路径是否落在上一轮受影响路径集合内（自身写入的回声）。</summary>
    private bool IsEcho(string fullPath)
    {
        var affected = Volatile.Read(ref _affectedFiles);
        foreach (var a in affected)
        {
            if (string.Equals(a, fullPath, StringComparison.OrdinalIgnoreCase))
                return true;
            if (fullPath.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || a.StartsWith(fullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;   // 文件/目录互相覆盖（复制目录、目录删除事件）
        }
        return false;
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _log.Warn($"任务 {_config.Name}：监听中断（缓冲溢出或连接断开），触发全量对账");
        TriggerNow();
        RebuildWatchersLater();
    }

    private void RebuildWatchersLater()
    {
        _watcherRebuildTimer?.Dispose();
        _watcherRebuildTimer = new Timer(_ =>
        {
            if (!_running) return;
            StartWatchers();
            if (_localWatcher is null || _remoteWatcher is null)
                RebuildWatchersLater();   // 路径仍未恢复，继续退避重挂
        }, null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    // ---------- 实时进度 ----------

    /// <summary>把通道进度事件聚合进 LiveProgress 快照（锁内追加，锁外整份替换）。</summary>
    private sealed class PassProgressReporter(SyncTaskRunner owner) : IProgress<Exec.SyncPassProgress>
    {
        public void Report(Exec.SyncPassProgress e)
        {
            lock (owner._liveGate)
            {
                if (e.Phase != Exec.SyncProgressPhase.Execute)
                {
                    // 扫描/比对阶段：保留上一轮动作计数与日志，只更新阶段与已扫描条目数
                    owner._live = owner._live with
                    {
                        Phase = e.Phase,
                        ScannedItems = e.ScannedItems >= 0 ? e.ScannedItems : owner._live.ScannedItems,
                        CurrentItem = null,
                    };
                    return;
                }
                if (e.LogLine is not null)
                {
                    owner._liveLog.Add(e.LogLine);
                    if (owner._liveLog.Count > 60) owner._liveLog.RemoveRange(0, owner._liveLog.Count - 60);
                }
                if (e.Failure is not null)
                {
                    owner._liveFailures.Add(e.Failure);
                    if (owner._liveFailures.Count > 60) owner._liveFailures.RemoveRange(0, owner._liveFailures.Count - 60);
                }
                owner._live = new LiveProgress(Exec.SyncProgressPhase.Execute,
                    e.Total, e.Done, e.Current, owner._liveLog.ToArray(), owner._liveFailures.ToArray(),
                    owner._nextRetryHint, Math.Max(0, e.BytesDone), e.PassStartedUtc, e.PassEndedUtc,
                    LastConflicts: owner._live.LastConflicts,
                    Totals: owner._totals,
                    BytesUp: owner._live.BytesUp,
                    BytesDown: owner._live.BytesDown);
            }
        }
    }

    /// <summary>
    /// 通道收尾快照：live 定稿（Phase=Idle、保留上轮计数/扫描总数/起止时间供 UI 查看）与状态切换
    /// 在同一锁内发布——UI 永远看到一致的 (状态, 阶段)，不再出现「状态=空闲但阶段=扫描中」。
    /// </summary>
    private void CompletePass(SyncTaskState endState, SyncPassSummary? summary, SyncPassResult result)
    {
        lock (_liveGate)
        {
            // 累计统计与文件动作历史跨轮累积——空轮询/下一轮不得抹掉上一轮结果（用户实测：明细刚出就被清空）
            // ConflictDetails/Actions 允许为 null（记录默认值）：异常/取消路径携带的空结果不得在此 NRE 崩掉通道线程
            _totals = _totals with
            {
                Copied = _totals.Copied + result.Copied,
                Deleted = _totals.Deleted + result.Deleted,
                Renamed = _totals.Renamed + result.Renamed,
                Conflicts = _totals.Conflicts + (result.ConflictDetails?.Count ?? 0),
                Failed = _totals.Failed + result.Failures.Count,
            };
            if (result.Actions is { Count: > 0 })
                _actionHistory.InsertRange(0, result.Actions);   // 最新在前
            if (_actionHistory.Count > 300)
                _actionHistory.RemoveRange(300, _actionHistory.Count - 300);
            var historySnapshot = _actionHistory.ToArray();
            // 冲突表保留「最近一次有冲突的明细」：空轮询/无冲突轮不得清空上一轮的冲突展示（用户实测：执行完就消失）
            var conflictsToShow = result.ConflictDetails is { Count: > 0 }
                ? result.ConflictDetails
                : _live.LastConflicts;

            _live = new LiveProgress(Exec.SyncProgressPhase.Idle,
                _live.Total, _live.Done, null, _liveLog.ToArray(), _liveFailures.ToArray(), _nextRetryHint,
                _live.BytesDone, _live.PassStartedUtc, DateTime.UtcNow,
                ScannedItems: -1,
                LastScanItems: result.ScannedEntries >= 0 ? result.ScannedEntries : _live.LastScanItems,
                LastConflicts: conflictsToShow,
                LastLog: result.LogEntries.ToArray(),
                LastActions: historySnapshot,
                Totals: _totals,
                BytesUp: result.UpBytes,
                BytesDown: result.DownBytes);
            _status = new SyncTaskStatus(endState,
                summary?.CompletedAtUtc ?? _status.LastPassAtUtc,
                summary ?? _status.LastSummary,
                _live);
        }
    }

    /// <summary>通道收尾：记录受影响路径抑制回声、丢弃排队中的回声触发（live/状态已在 CompletePass 原子发布）。</summary>
    private void FinishLive(SyncPassResult result)
    {
        string[] affected = result.AffectedFiles as string[] ?? [.. result.AffectedFiles ?? []];
        Interlocked.Exchange(ref _affectedFiles, affected);
        lock (_gate)
        {
            _passRequested = false;   // 本轮写入引发的回声事件已触发排队（写入发生在防抖窗内），丢弃之
        }
    }

    // ---------- 重试 ----------

    private void ArmRetry()
    {
        var delay = _retryDelays[Math.Min(_retryIndex, _retryDelays.Length - 1)];
        _retryIndex++;
        _nextRetryHint = $"失败动作将于 {delay.TotalSeconds:0} 秒后自动重试（退避节奏 5秒→15秒→45秒→5分钟）";
        _retryTimer?.Dispose();
        _retryTimer = new Timer(_ =>
        {
            lock (_gate) { _retryDue = true; Pulse(); }
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private void StopRetryTimer()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    // ---------- 工具 ----------

    private void SetState(SyncTaskState state)
    {
        lock (_liveGate)
        {
            _status = _status with { State = state };
        }
    }

    private void TeardownTimersAndWatchers()
    {
        _debounceTimer?.Dispose();
        _pollTimer?.Dispose();
        _retryTimer?.Dispose();
        _watcherRebuildTimer?.Dispose();
        _debounceTimer = _pollTimer = _retryTimer = _watcherRebuildTimer = null;
        _localWatcher?.Dispose();
        _remoteWatcher?.Dispose();
        _localWatcher = _remoteWatcher = null;
    }

    private sealed class NullLogger : ISyncLogger
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
    }
}
