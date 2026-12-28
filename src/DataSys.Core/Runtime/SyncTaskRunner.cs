using DataSys.Core.Config;
using DataSys.Core.Exec;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Scan;
using DataSys.Core.State;

namespace DataSys.Core.Runtime;

/// <summary>
/// 单个同步任务的运行时：双端 FileSystemWatcher（防抖，带最大等待）+ 周期对账 + 失败退避重试，
/// 串行执行同步通道。根目录不可达时置 Error 并退避重试（重连恢复）。
/// 读不出来的目录（v1.7.5）不阻塞同步：其余照常同步，退避重试只做增量复查（不整树重扫），
/// 全部恢复后立即接一轮全量补齐。
/// 失败动作（v1.7.6）同样定点重试：退避到点只重判重执行失败的那些路径（改名失败/超过 200 条回退全量）。
/// </summary>
public sealed class SyncTaskRunner : IDisposable
{
    private static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(5)];

    /// <summary>详情面板实时清单的条数上限（失败动作 / 读不出来的目录）：只留最新一段，海量失败不撑爆界面。</summary>
    internal const int MaxLiveFailures = 60;

    /// <summary>读不出来的目录逐条写日志的上限：超出只写汇总（完整清单在界面与日志文件里都有迹可循）。</summary>
    internal const int MaxLoggedScanErrors = 20;

    /// <summary>监听被证明有效时对账间隔的下限（秒）：事件触达是实时路径，对账只是兜底。</summary>
    internal const int ProvenWatcherPollFloorSec = 300;

    /// <summary>增量同步开启且监听有效时的对账下限（秒，v2.0.0 S3）：事件是实时路径，
    /// 增量让兜底对账的成本只剩整树重扫+全量比对，5 分钟一次仍太频繁。</summary>
    internal const int IncrementalProvenWatcherPollFloorSec = 900;

    /// <summary>对账间隔：监听已被证明能收到变更（两端收到过事件且未出错重建）时拉长到下限，
    /// 否则（网盘映射盘收不到通知）保持配置值。增量开启时下限放宽到 15 分钟（v2.0.0 S3）。</summary>
    internal static int EffectivePollIntervalSec(bool watchersProvenAlive, int configuredSec, bool incrementalSync = false)
        => watchersProvenAlive
            ? Math.Max(configuredSec, incrementalSync ? IncrementalProvenWatcherPollFloorSec : ProvenWatcherPollFloorSec)
            : configuredSec;

    private readonly SyncTaskConfig _config;
    private readonly string _localRoot;   // 规范化后的任务根（8.3 短名展开、分隔符统一）：监听/扫描/回声键共用
    private readonly string _remoteRoot;
    private readonly CachedStateStore _store;
    private readonly ExcludeMatcher _filter;
    private readonly History.HistoryStore _history;
    private readonly ISyncLogger _log;
    private readonly TimeSpan[] _retryDelays;
    private readonly Func<SyncPassOptions, SyncPassResult> _passRunner;
    private readonly Func<SyncPassOptions, IReadOnlyList<Exec.FailedAction>, IReadOnlyList<ScanError>, SyncPassResult> _retryRunner;
    private readonly Func<IReadOnlyList<ScanError>, CancellationToken, IReadOnlyList<ScanError>> _probeRunner;
    private readonly Action<string>? _beforeRestoreFile;   // 测试接缝：还原每个文件前调用（阻塞以确定性地验证取消）；生产 null

    private readonly object _gate = new();
    private bool _passRequested;
    private bool _manualSync;   // 用户显式「立即同步」：FinishLive 不得清理（与回声旗标分离）
    private bool _pollDue;
    private bool _retryDue;
    private bool _inPass;   // 通道进行中：期间到达的 watcher 事件先登记路径，收尾时统一裁决（当场无法判回声）
    private readonly object _pendingGate = new();
    private readonly List<string> _pendingFsEvents = [];   // 进行中到达的事件路径（上限 1 万，防首轮 60 万写入撑爆）
    private bool _running;
    private bool _paused;
    private int _retryIndex;
    private CancellationTokenSource? _passCts;   // 进行中通道的取消源（_gate 内读写）：Stop/Dispose 先取消再等待

    // 待处理状态：只在通道循环线程（PassLoop/RunOnePass/RunProbePass/RunTargetedRetryPass）读写，不需要加锁
    private IReadOnlyList<ScanError> _pendingScanDirs = [];             // 上一轮读不出来的目录：重试只增量复查这些
    private IReadOnlyList<Exec.FailedAction> _pendingFailedActions = []; // 上一轮失败的动作：重试只定点重判这些路径
    private bool _retryScanErrorsOnly;                        // 当前的重试是否只为「读不出来的目录」而武装
    private bool _retryArmedForActions;                       // 当前的重试是否为「失败动作」而武装（定点重试准入）
    private bool _fullPassDue;                                // 复查发现目录已恢复：立即接一轮全量

    private Thread? _loop;
    private FileSystemWatcher? _localWatcher;
    private FileSystemWatcher? _remoteWatcher;
    private int _localAlive;    // 该侧监听自（重）挂载以来收到过真实事件：0/1，Volatile 读写
    private int _remoteAlive;
    private Timer? _debounceTimer;
    private Timer? _pollTimer;
    private Timer? _retryTimer;
    private Timer? _watcherRebuildTimer;
    private DateTime _debounceDeadlineUtc;   // 本段静默期的最大等待死线（_gate 内读写，v1.7.6）
    private bool _debounceArmed;             // 防抖定时器当前是否已武装（_gate 内读写）

    /// <summary>防抖最大等待（v1.7.6）：持续写入不得饿死触发——静默期最长等这么久，到点即触发一轮。
    /// 旧实现每个事件都把静默期从头重置，写入间隔小于防抖的文件（采集/日志）永远等不到触发，
    /// 改动只能靠周期对账（监听可用时下限 5 分钟）才被看见。测试可注入小值。</summary>
    internal TimeSpan MaxDebounceWait { get; init; } = TimeSpan.FromSeconds(10);

    public SyncTaskRunner(SyncTaskConfig config, string stateDbPath,
        ISyncLogger? logger = null, TimeSpan[]? retryDelays = null,
        Func<SyncPassOptions, SyncPassResult>? passOverride = null,
        Func<SyncPassOptions, IReadOnlyList<Exec.FailedAction>, IReadOnlyList<ScanError>, SyncPassResult>? retryOverride = null,
        Func<IReadOnlyList<ScanError>, CancellationToken, IReadOnlyList<ScanError>>? probeOverride = null,
        Action<string>? beforeRestoreFile = null)
    {
        _config = config;
        _beforeRestoreFile = beforeRestoreFile;
        _localRoot = CanonicalRoot(config.LocalPath);
        _remoteRoot = CanonicalRoot(config.RemotePath);
        // 基线常驻内存：首轮 LoadBaseline 后驻留，此后每轮通道不再全量读库（写穿落库，语义不变）
        _store = new CachedStateStore(new SqliteStateStore(stateDbPath));
        _filter = new ExcludeMatcher(config.ExcludePatterns);
        _log = logger ?? NullSyncLogger.Instance;
        _retryDelays = retryDelays ?? DefaultRetryDelays;
        // 通道入口接缝：默认走真实 SyncPass.Run；测试注入以模拟长通道、验证取消语义
        _passRunner = passOverride ?? (options => SyncPass.Run(
            _config.Mode, _localRoot, _remoteRoot, _store, _filter, options));
        // 定点重试入口接缝（v1.7.6）：默认走真实 SyncPass.RetryFailed
        _retryRunner = retryOverride ?? ((options, failed, scanErrors) => SyncPass.RetryFailed(
            _config.Mode, _localRoot, _remoteRoot, _store, _filter, options, failed, scanErrors));
        // 增量复查入口接缝（v1.8.1）：默认走真实 SyncPass.ProbeUnreadable
        _probeRunner = probeOverride ?? ((scanErrors, cancel) =>
            SyncPass.ProbeUnreadable(_localRoot, _remoteRoot, scanErrors, cancel));
        // 历史版本库与状态库同根（%APPDATA%\DataSys\state\history\任务名\…），测试亦随沙盒目录隔离
        _history = new History.HistoryStore(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stateDbPath))!, "history"),
            config.Name, Math.Max(1, config.HistoryMaxVersions),
            TimeSpan.FromDays(Math.Max(1, config.HistoryRetentionDays)),   // v2.0.2：直接构造 runner 也夹取（负天数的截止时间落在未来会刚存档就删）
            maxTotalBytes: Math.Max(0, config.HistoryMaxMB) * 1024L * 1024L,   // v2.0.0 S2-b：总量上限（0=不限）
            _log);
        _status = new SyncTaskStatus(SyncTaskState.Idle, null, null);
    }

    /// <summary>任务根统一规范化（Path.GetFullPath）：8.3 短名展开成长名、分隔符统一反斜杠。
    /// 配置里手写短名路径（dir /x、旧对话框复制来的）时，FSW 事件按配置原样报短名，引擎侧
    /// FullPath（内含 GetFullPath）却产出长名——回声键与事件路径比对不上，每轮有写入的同步
    /// 之后必跟一轮空的全量扫描（v1.7.5 真实 exe 烟测诊断锁定：键=长名、事件=短名）。
    /// 规范化一次，监听/扫描/回声键下游天然一致；配置对象保持用户原文（展示与 Reload 比对不受影响）。</summary>
    private static string CanonicalRoot(string path) => Path.GetFullPath(path);

    /// <summary>任务名（来自配置）。</summary>
    public string Name => _config.Name;
    public SyncTaskConfig Config => _config;

    /// <summary>当前生效的对账间隔（秒）——随监听可用性自适应（测试与日志观察用）。</summary>
    internal int CurrentPollIntervalSec { get; private set; }

    /// <summary>双端监听是否都被真实事件证明可用（未出错重建且收到过事件）。</summary>
    internal bool WatchersProvenAlive => Volatile.Read(ref _localAlive) != 0 && Volatile.Read(ref _remoteAlive) != 0;

    // ---------- 增量同步的测试钩子（生产代码不用） ----------

    /// <summary>测试诊断：一侧当前的脏目录。</summary>
    internal HashSet<string> DirtyDirsForTest(bool isLocal)
        => _snapshots.DirtyForTest(isLocal ? _localRoot : _remoteRoot);

    internal bool RootDirtyForTest(bool isLocal)
        => _snapshots.IsRootDirtyForTest(isLocal ? _localRoot : _remoteRoot);

    internal bool SnapshotPublishedForTest(bool isLocal)
        => _snapshots.IsPublishedForTest(isLocal ? _localRoot : _remoteRoot);

    /// <summary>测试入口：模拟一侧的监听事件 / 监听出错（私有处理逻辑与生产同一入口）。</summary>
    internal void RaiseFsEventForTest(bool isLocal, FileSystemEventArgs e) => OnFsEvent(isLocal, e);
    internal void RaiseWatcherErrorForTest() => OnWatcherError(this, new ErrorEventArgs(new IOException("测试注入的监听中断")));

    private SyncTaskStatus _status;
    private LiveProgress _live = LiveProgress.Empty;
    private readonly object _liveGate = new();
    private readonly List<string> _liveLog = [];
    private readonly List<Exec.FailedAction> _liveFailures = [];
    private string _nextRetryHint = "";
    private readonly List<SyncActionRecord> _actionHistory = [];   // 文件动作历史（新在前，上限 300）
    private Exec.CumulativeStats _totals = Exec.CumulativeStats.Empty;
    private EchoIndex _echo = EchoIndex.From([]);   // 上一轮受影响路径索引：其事件按回声忽略（不可变整份替换）
    private readonly ScanSnapshotStore _snapshots = new();   // v2.0.0 S3：增量扫描的每侧快照与脏目录（IncrementalSync 开启时使用）

    /// <summary>清空运行期累计计数（v2.0.0 S5-b：结果明细窗「清零」按钮入口）。
    /// 同锁内重发 live 快照，UI 下一秒刷新立即看到归零，不必等下一轮通道。</summary>
    public void ResetTotals()
    {
        lock (_liveGate)
        {
            _totals = Exec.CumulativeStats.Empty;
            _live = _live with { Totals = _totals };
        }
    }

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
        CurrentPollIntervalSec = Math.Max(1, _config.PollIntervalSec);
        // 防抖计时器：事件到达即重置静默期，静默期满触发一轮通道
        _debounceTimer = new Timer(_ => EchoTrigger(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pollTimer = new Timer(_ => { lock (_gate) { _pollDue = true; Pulse(); } },
            null, TimeSpan.Zero, TimeSpan.FromSeconds(Math.Max(1, _config.PollIntervalSec)));
        // 首轮对账请求必须在循环线程启动前置位：若在 Start() 末尾 TriggerNow，
        // 轮询计时器的零拍首tick可能已让 pass1 开跑，首轮触发落进「进行中」窗口——
        // manual 旗标按语义会在通道收尾后立刻补跑一轮（v1.7.0 曾因此把 4 个计时类测试全部打挂）
        lock (_gate) { _manualSync = true; }
        _loop = new Thread(PassLoop) { IsBackground = true, Name = $"datasync-{_config.Name}" };
        _loop.Start();
        _log.Info($"任务启动：{_config.Name}（{_config.Mode}）本地={_config.LocalPath} 远程={_config.RemotePath}");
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

    /// <summary>立即触发一轮通道（跳过防抖）。暂停/停止状态下拒绝并返回 false（v1.8.1：
    /// 托盘「全部立即同步」据此对暂停任务给出明确提示，不再静默空操作），否则接受并返回 true。
    /// 用户显式请求走独立旗标 _manualSync：通道进行中的点击在收尾后仍会被执行，
    /// 绝不与回声旗标一起被 FinishLive 丢弃（旧实现两者共用旗标，进行中的点击会被静默吞掉）。</summary>
    public bool TryTriggerNow()
    {
        lock (_gate)
        {
            if (!_running || _paused) return false;
            _manualSync = true;
            Pulse();
            return true;
        }
    }

    /// <summary>兼容入口：触发结果不关心时使用（行为同 TryTriggerNow，只是丢弃返回值）。</summary>
    public void TriggerNow() => TryTriggerNow();

    /// <summary>历史还原请求（_gate 内读写）。Single 非 null = 只还原这一个版本（「还原此版本」入口）；
    /// 否则按 Folder + AsOf 取「归档时间晚于 AsOf 的最早一份」（「还原文件夹到时间点」入口）。</summary>
    internal readonly record struct RestoreRequest(string Folder, DateTime AsOf, History.HistoryStore.HistoryVersion? Single);

    private RestoreRequest? _restoreRequest;   // 历史还原请求（_gate 内读写，v2.0.0 S2-c）
    private RestoreRequest? _lastFailedRestore;   // v2.0.3：最近一次有文件失败的还原请求（供界面「重试还原」）
    private int _restoreRunning;   // 还原通道执行中（Volatile）
    private bool _verifyDue;   // 全量内容校验请求（v2.0.0 S4，仅手动触发）
    private int _verifyRunning;   // 校验通道执行中（Volatile）

    /// <summary>历史还原排队中或正在执行（v2.0.3：历史窗体据此把还原按钮切换成「取消还原」）。</summary>
    public bool IsRestorePendingOrRunning
    {
        get
        {
            lock (_gate)
            {
                return _restoreRequest is not null
                       || (Volatile.Read(ref _restoreRunning) != 0 && _status.State == SyncTaskState.Syncing);
            }
        }
    }

    /// <summary>最近一次还原有文件失败、且还没被重试/新的还原请求取代（界面「重试还原」入口依据）。</summary>
    public bool HasFailedRestoreToRetry
    {
        get { lock (_gate) return _lastFailedRestore is not null; }
    }

    /// <summary>取消排队中或正在执行的还原（v2.0.3）。排队中直接撤销；执行中取消当前通道——
    /// 当前文件完成后停止（逐文件边界检查取消），已还原的文件保持已还原（当前内容已存档可撤销）。
    /// 返回是否真的取消了（没有排队/执行中的还原时为 false）。</summary>
    public bool TryCancelRestore()
    {
        bool running;
        lock (_gate)
        {
            if (_restoreRequest is not null)
            {
                _restoreRequest = null;
                return true;
            }
            running = Volatile.Read(ref _restoreRunning) != 0;
            if (!running) return false;
        }
        return TryCancelCurrentPass();
    }

    /// <summary>重新排队最近一次失败的还原（v2.0.3：失败文件锁定解除等场景不必重新选时间点/选版本）。
    /// 暂停/停止或没有待重试的失败还原时返回 false。</summary>
    public bool TryRetryLastRestore()
    {
        lock (_gate)
        {
            if (!_running || _paused || _lastFailedRestore is null) return false;
            _restoreRequest = _lastFailedRestore;
            _lastFailedRestore = null;
            Pulse();
            return true;
        }
    }

    /// <summary>全量内容校验已排队或正在执行（v2.0.1：界面据此把「内容校验」按钮切换成「取消校验」）。
    /// 「执行中」以通道确实在进行中为准：状态是在通道收尾时发布的，而执行标志要等通道循环回到外层才清——
    /// 只看标志的话，收尾之后的一小段时间里状态已是空闲、按钮却还停在「取消校验」。</summary>
    public bool IsVerifyPendingOrRunning
    {
        get
        {
            lock (_gate)
            {
                return _verifyDue
                       || (Volatile.Read(ref _verifyRunning) != 0 && _status.State == SyncTaskState.Syncing);
            }
        }
    }

    /// <summary>取消排队中或执行中的全量内容校验（v2.0.1：百万文件级的校验以小时计，必须能停）。
    /// 排队中：直接撤销，不影响正在跑的普通通道；执行中：取消当前通道——与「停止任务」走同一条
    /// 取消路径（已完成动作的基线已落库、临时文件清理、快照作废），任务本身继续运行。
    /// 返回是否真的取消了（没有排队/执行中的校验时为 false）。</summary>
    public bool TryCancelVerify()
    {
        bool running;
        lock (_gate)
        {
            var due = _verifyDue;
            _verifyDue = false;
            running = Volatile.Read(ref _verifyRunning) != 0;
            if (!due && !running) return false;
        }
        if (running) TryCancelCurrentPass();
        return true;
    }

    /// <summary>取消当前正在执行的通道（不停止任务）。没有进行中的通道时返回 false。</summary>
    public bool TryCancelCurrentPass()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _passCts;
        if (cts is null) return false;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        return true;
    }

    /// <summary>请求一轮「全量内容校验」（v2.0.0 S4）：先跑一轮全量同步，再对两端元数据一致的
    /// 文件逐个比对内容哈希、按语义修复偏差。把两端全部文件各读一遍，耗时可能很长；可随时取消。
    /// 暂停/停止状态下拒绝并返回 false。</summary>
    public bool TryVerifyContentNow()
    {
        lock (_gate)
        {
            if (!_running || _paused) return false;
            _verifyDue = true;
            Pulse();
            return true;
        }
    }

    /// <summary>请求「把文件夹还原到时间点」（v2.0.0 S2-c）：在通道循环内串行执行——
    /// 还原期间不跑同步通道，避免还原写到一半被同步按新者胜覆盖回去。
    /// 暂停/停止状态下拒绝并返回 false（与 TryTriggerNow 同口径）。</summary>
    public bool TryRestoreHistory(string folderRel, DateTime asOf)
    {
        lock (_gate)
        {
            if (!_running || _paused) return false;
            _restoreRequest = new RestoreRequest(folderRel, asOf, null);
            _lastFailedRestore = null;
            Pulse();
            return true;
        }
    }

    /// <summary>请求「还原这一个历史版本」（v2.0.1：单版本还原同样下沉到通道循环内串行执行）。
    /// v1.9 起这个入口一直在界面线程上直接往两端覆盖——不存档、不原子、与同步通道并发，
    /// 总纲 S2-c 指出的竞态与 2.0 的「每个被改写的文件都先存历史」口径都只修了文件夹还原。
    /// 暂停/停止状态下拒绝并返回 false。</summary>
    public bool TryRestoreVersion(History.HistoryStore.HistoryVersion version)
    {
        lock (_gate)
        {
            if (!_running || _paused) return false;
            if (!_history.Owns(version.ArchivePath)) return false;   // 只接受本任务历史库里的归档
            _restoreRequest = new RestoreRequest(version.RelPath, version.ArchivedAt, version);
            _lastFailedRestore = null;
            Pulse();
            return true;
        }
    }

    /// <summary>防抖定时器到点：与用户显式请求分开，产生的旗标允许被收尾清理（回声丢弃）。</summary>
    private void EchoTrigger()
    {
        lock (_gate)
        {
            _debounceArmed = false;   // 到点即解除武装：后续事件开启新一段静默期（含新死线）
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
            bool probe;      // 这一轮走增量复查（声明在锁外：锁块内赋值，锁块外使用）
            bool targeted;   // 这一轮走定点重试（失败动作只重判那些路径，v1.7.6）
            bool eventTriggered;   // 这一轮走增量扫描（纯事件触发且开关开启，v2.0.0 S3）
            bool restore;    // 这一轮走历史还原（v2.0.0 S2-c，还原期间不跑同步）
            bool verify;     // 这一轮走全量内容校验（v2.0.0 S4，手动触发）
            bool firstPass;  // 首轮对账（启动后的第一通道，通常是全量大扫描，v2.2.1 摘要单独立标签）
            bool trigManual, trigEvent, trigPoll, trigFull;   // 触发来源（v2.2.1 摘要标签；锁内取样）
            string triggerLabel;
            RestoreRequest restoreRequest = default;
            lock (_gate)
            {
                while (_running && !_passRequested && !_manualSync && !_pollDue && !_retryDue && !_fullPassDue && _restoreRequest is null && !_verifyDue)
                    Monitor.Wait(_gate, 500);
                if (!_running) return;   // 已停止：线程退出（原先此处会空转烧 CPU 直到进程退出）
                run = (_passRequested || _manualSync || _pollDue || _retryDue || _fullPassDue || _restoreRequest is not null || _verifyDue) && !_paused;
                // 纯重试触发（期间没有手动/监听/轮询/全量补跑请求）时分流：
                // 只有读不出来的目录 → 增量复查；失败动作满足定点条件 → 定点重试；其余 → 全量通道
                var pureRetry = _retryDue && !_passRequested && !_manualSync && !_pollDue && !_fullPassDue;
                probe = pureRetry && ShouldProbeRetry(_pendingScanDirs.Count, _pendingFailedActions.Count, _retryScanErrorsOnly);
                targeted = pureRetry && !probe && ShouldRetryTargeted(
                    _pendingFailedActions.Count, HasRenameFailure(_pendingFailedActions), _retryArmedForActions);
                // 纯事件触发（防抖到点，且不掺手动/轮询/全量补跑）且两侧监听都被真实事件证明可用，
                // 才允许增量扫描；其余触发一律全量（v2.0.0 S3；v2.0.1 补「监听有效」门控）
                eventTriggered = AllowIncrementalPass(_passRequested, _manualSync, _pollDue, _fullPassDue,
                    _config.IncrementalSync, WatchersProvenAlive);
                // 纯还原请求（不与其他触发混合）走历史还原通道；混合时同步先行、还原请求保留到下一拍
                restore = _restoreRequest is not null && !_passRequested && !_manualSync && !_pollDue && !_retryDue && !_fullPassDue && !_verifyDue;
                if (restore)
                {
                    restoreRequest = _restoreRequest!.Value;
                    _restoreRequest = null;
                }
                // 纯校验请求走内容校验通道；混合时先跑普通通道、校验请求保留到下一拍
                verify = _verifyDue && !_passRequested && !_manualSync && !_pollDue && !_retryDue && !_fullPassDue && _restoreRequest is null;
                // 触发来源在旗标清零前取样（v2.2.1 摘要标签）：手动 > 事件 > 轮询 > 补跑，首轮优先
                firstPass = _passesRun == 0;
                trigManual = _manualSync;
                trigEvent = _passRequested;
                trigPoll = _pollDue;
                trigFull = _fullPassDue;
                _passRequested = _manualSync = _pollDue = _retryDue = _fullPassDue = false;
                if (verify) _verifyDue = false;   // v2.0.1：只有真的被执行才清——旧实现无条件清零，与其他触发撞拍时用户点的校验被静默丢弃
            }
            if (!run) continue;
            _passesRun++;
            triggerLabel = PassTriggerLabel(firstPass, verify, trigManual, trigEvent, trigPoll, trigFull);
            if (restore)
            {
                Volatile.Write(ref _restoreRunning, 1);
                try { RunRestorePass(restoreRequest); }
                finally { Volatile.Write(ref _restoreRunning, 0); }
            }
            else if (verify)
            {
                Volatile.Write(ref _verifyRunning, 1);   // 界面据此把「内容校验」切成「取消校验」
                try { RunOnePass(allowIncremental: false, verifyContent: true, triggerLabel: triggerLabel); }
                finally { Volatile.Write(ref _verifyRunning, 0); }
            }
            else if (probe) RunProbePass();
            else if (targeted) RunTargetedRetryPass();
            else RunOnePass(allowIncremental: eventTriggered, triggerLabel: triggerLabel);
        }
    }

    /// <summary>事件通道是否走增量扫描（纯函数，测试锁定）：纯事件触发 + 任务开启增量 + 两侧监听都被真实事件
    /// 证明可用。监听不可用的那一侧永远等不到标脏，它的快照是过期的——增量通道会拿过期快照比对，
    /// 所以宁可全量（没有变更通知的网盘：轮询/事件通道都是全量，与 2.0 之前行为一致）。</summary>
    internal static bool AllowIncrementalPass(bool passRequested, bool manualSync, bool pollDue, bool fullPassDue,
        bool incrementalSync, bool watchersProvenAlive)
        => passRequested && !manualSync && !pollDue && !fullPassDue && incrementalSync && watchersProvenAlive;

    /// <summary>监听事件的标脏规则（v2.0.1 抽成静态：生产与测试同一入口）。条目变动 → 父目录；
    /// 改名 → 新父目录 + 旧父目录（跨目录移动/文件夹改名时，旧子树的条目靠旧父目录的重扫移出、
    /// 新子树靠新父目录的重扫纳入；只标新父目录时旧目录的快照一直是旧的，改名被拆成「复制 + 延迟删除」）。</summary>
    internal static void MarkEventDirty(Scan.ScanSnapshotStore snapshots, string localRoot, string remoteRoot,
        bool isLocal, string fullPath, string? oldFullPath = null)
    {
        var root = isLocal ? localRoot : remoteRoot;
        snapshots.MarkDirtyByFullPath(root, fullPath);
        if (!string.IsNullOrEmpty(oldFullPath))
            snapshots.MarkDirtyByFullPath(root, oldFullPath.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>通道收尾：引擎自己写过的路径（复制落位/改名/删除/建目录/时间戳写回）把父目录标脏。
    /// 不依赖这些写入的监听事件——事件异步到达，下一轮通道若先开始，对端目录的快照就是旧的
    /// （旧快照 + 并集范围 = 把「刚同步过去的文件」当成对端已删除）。</summary>
    internal static void MarkWrittenDirty(Scan.ScanSnapshotStore snapshots, string localRoot, string remoteRoot,
        IReadOnlyList<Exec.AffectedWrite>? writes)
    {
        if (writes is null) return;
        foreach (var w in writes)
        {
            var p = w.Path.Replace('/', Path.DirectorySeparatorChar);
            if (UnderRoot(p, localRoot)) snapshots.MarkDirtyByFullPath(localRoot, p);
            else if (UnderRoot(p, remoteRoot)) snapshots.MarkDirtyByFullPath(remoteRoot, p);
        }
    }

    private static bool UnderRoot(string fullPath, string root)
        => fullPath.Length > root.Length && fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);

    /// <summary>增量复查的准入条件（纯函数，测试锁定）：这一轮重试只为「读不出来的目录」而武装，
    /// 且上一轮没有失败动作——有失败动作时定点重试/全量优先；根目录不可达等通道级错误武装的重试
    /// 也必须全量（要确认整棵树是否恢复）。</summary>
    internal static bool ShouldProbeRetry(int pendingScanDirs, int pendingActionFailures, bool retryArmedForScanErrors)
        => pendingScanDirs > 0 && pendingActionFailures == 0 && retryArmedForScanErrors;

    /// <summary>定点重试的路径数上限：超过走全量通道（一次失败风暴多半意味着批量语义问题，全量比对才是权威口径）。</summary>
    internal const int MaxTargetedRetryPaths = 200;

    /// <summary>失败动作里是否含改名：改名配对需要整树快照（一侧消失+另一侧新出现的全局视角），
    /// 子集上配对会把两个互不相关的失败路径误配成一次改名——含改名的重试回退全量通道。</summary>
    internal static bool HasRenameFailure(IReadOnlyList<Exec.FailedAction> failures)
        => failures.Any(f => f.Action.Kind is ActionKind.RenameLocal or ActionKind.RenameRemote);

    /// <summary>定点重试的准入条件（纯函数，测试锁定）：重试为失败动作武装（非通道级错误、非纯扫描错误）、
    /// 有失败动作、数量在上限内、且不含改名失败。</summary>
    internal static bool ShouldRetryTargeted(int failedCount, bool hasRenameFailure, bool armedForActions)
        => armedForActions && failedCount > 0 && failedCount <= MaxTargetedRetryPaths && !hasRenameFailure;

    // ---------- v2.2.1 轮次小结日志 ----------

    private int _passesRun;   // 本实例已跑过的通道数（含还原/复查/定点）：首轮对账单独立标签

    /// <summary>触发方式标签（纯函数，测试锁定）：启动首轮优先（首个对账通常是一次全量大扫描），
    /// 其余按来源取最强的一个；全不匹配时「自动」兜底（按 run 判定不可达）。</summary>
    internal static string PassTriggerLabel(bool firstPass, bool verifyContent, bool manual, bool eventSource, bool poll, bool fullPassDue)
        => firstPass ? "启动首轮"
         : verifyContent ? "内容校验"
         : manual ? "手动同步"
         : eventSource ? "事件触发"
         : poll ? "周期对账"
         : fullPassDue ? "补跑全量"
         : "自动";

    /// <summary>扫描模式标签：仅纯事件触发且增量开启且监听有效（allowIncremental）才走增量，其余全量。</summary>
    internal static string PassModeLabel(bool allowIncremental)
        => allowIncremental ? "增量" : "全量";

    /// <summary>每轮同步结束的小结行（纯函数，测试锁定）。只在这一轮有动作、有失败/读不了（目录或文件）
    /// 或耗时 ≥1 秒时返回内容，空闲空轮返回 null 不刷屏。</summary>
    internal static string? BuildPassSummaryLog(string taskName, string trigger, string mode,
        int scannedEntries, TimeSpan duration,
        int copied, long copiedBytes, int deleted, int renamed, int conflicts, int failed,
        int scanErrors, int unknownFiles, long workingSetBytes)
    {
        var hasWork = copied + deleted + renamed + conflicts > 0 || failed > 0 || scanErrors > 0 || unknownFiles > 0;
        if (!hasWork && duration < TimeSpan.FromSeconds(1)) return null;
        var scan = scannedEntries >= 0 ? $"扫描 {scannedEntries.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} 项，" : "";
        var bytes = copied > 0 ? $"共 {FormatBytes(copiedBytes)}" : "";
        var mb = (long)Math.Round(workingSetBytes / 1024d / 1024d);
        return $"任务 {taskName}：本轮完成（{trigger}，{mode}）{scan}用时 {duration.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} 秒；"
             + $"复制 {copied} 个{bytes}，删除 {deleted}，改名 {renamed}，冲突 {conflicts}，失败 {failed}；内存 {mb} MB";
    }

    /// <summary>紧凑字节数（0.# 单位）：8 B / 3.5 KB / 520 MB / 1.3 GB。</summary>
    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KB",
        _ => $"{bytes} B",
    };

    /// <summary>当前进程工作集（任务管理器同口径）。失败吞掉返回 -1（摘要行照常写，只是没有内存段）。</summary>
    private static long ProcessWorkingSetBytes()
    {
        try { using var p = System.Diagnostics.Process.GetCurrentProcess(); return p.WorkingSet64; }
        catch { return -1; }
    }

    private void RunOnePass(bool allowIncremental = false, bool verifyContent = false, string triggerLabel = "自动")
    {
        var passStartedUtc = DateTime.UtcNow;   // 摘要行用时口径与 PassStartedUtc 同源
        // 通道开始快照：状态与阶段原子置位（Syncing + Scan 同帧发布）；日志/失败清单按「最近一轮」语义清空
        lock (_liveGate)
        {
            _liveLog.Clear();
            _liveFailures.Clear();
            _status = _status with { State = SyncTaskState.Syncing };
            _live = _live with
            {
                Phase = Exec.SyncProgressPhase.Scan,
                PhaseTotal = 0,   // 上一轮若是内容校验，候选总数不得带进新一轮
                Failures = [],
                ScanErrors = [],
                UnknownFiles = [],
                BytesDone = 0,
                BytesTotal = -1,
                CurrentBytesDone = -1,
                CurrentBytesTotal = -1,
                PassStartedUtc = passStartedUtc,
                PassEndedUtc = null,
                ScannedItems = 0,
                CurrentItem = null,
            };
        }
        _echo = EchoIndex.From([]);   // 新通道开始：清空上一轮回声索引（新写入的路径由 FinishLive 记录）
        _inPass = true;   // 通道期间的事件进待裁决清单（见 OnFsEvent）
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
                // 任务配置的限速接到通道（v1.7.4 前这里没传，界面上的限速设置从未生效）
                SpeedLimitBytesPerSecond = _config.SpeedLimitKBps > 0 ? _config.SpeedLimitKBps * 1024L : null,
                // 增量扫描（v2.0.0 S3）：开关开启时每轮都挂快照存储——全量通道发布快照，
                // 事件触发的通道（allowIncremental）只重扫脏目录；手动/轮询/补跑强制全量
                Incremental = _config.IncrementalSync ? _snapshots : null,
                ForceFullScan = !allowIncremental,
                // 全量内容校验（v2.0.0 S4）：仅手动触发（常规通道结束后比对全部一致文件的内容哈希）
                VerifyAllContent = verifyContent,
            });
            var summary = SyncPassSummary.From(DateTime.UtcNow, result);
            // 扫描说明落引擎日志（v2.0.0 S3/S4）：增量「重扫 N/M」、内容校验在外部日志与烟测可见
            if (result.ScanNote is not null)
                _log.Info($"任务 {_config.Name}：{result.ScanNote}");

            // 读不出来的目录（v1.7.5）：通道照常完成，这里只负责把清单写进日志便于排查——
            // 界面清单走 LiveProgress.ScanErrors，重试走下面的既有退避节奏
            if (result.ScanErrors.Count > 0)
            {
                _log.WarnC($"任务 {_config.Name}：扫描时有 {result.ScanErrors.Count} 个目录读不了，已跳过（其下文件本轮不动），其余文件照常同步");
                foreach (var e in result.ScanErrors.Take(MaxLoggedScanErrors))
                    _log.WarnC($"任务 {_config.Name}：读不了【{(e.OnLocalSide ? "本地" : "远程")}】{e.RelPath}：{e.Reason}");
                if (result.ScanErrors.Count > MaxLoggedScanErrors)
                    _log.WarnC($"任务 {_config.Name}：……另有 {result.ScanErrors.Count - MaxLoggedScanErrors} 个目录读不了，详见界面清单");
            }

            // 哈希/内容裁决读不到的文件（v1.7.6）：本轮按未知保护。文件日志记录「为什么这个文件没同步」，
            // 否则外部（用户排查/烟测）完全看不到这一轮发生了什么
            if (result.UnknownFileCount > 0)
                _log.Info($"任务 {_config.Name}：{result.UnknownFileCount} 个文件暂时读不了（被占用等），本轮未同步、基线未动，稍后自动重试");

            // v2.2.1：每轮一行小结（触发方式/全量增量/扫描条数/用时/动作计数/内存）——真实网络盘
            // 试运行的性能与压力分析数据来源。只在有动作、有失败（或读不了）或耗时 ≥1 秒时写，
            // 空闲空轮不刷屏；取消的通道不写（另有「通道已取消」日志）
            var summaryLine = BuildPassSummaryLog(_config.Name, triggerLabel, PassModeLabel(allowIncremental),
                result.ScannedEntries, DateTime.UtcNow - passStartedUtc,
                result.Copied, result.UpBytes + result.DownBytes,
                result.Deleted, result.Renamed, result.Conflicts, result.Failures.Count,
                result.ScanErrors.Count, result.UnknownFileCount, ProcessWorkingSetBytes());
            if (summaryLine is not null)
                _log.Info(summaryLine);

            // 重试状态必须在 CompletePass 之前更新：它是 Live 快照的唯一发布点，
            // 发布之后再改 _nextRetryHint，UI 永远看不到新值
            // （v1.7.0 前靠回声空轮「再发布一次」意外掩盖，回声空轮修复后暴露）。
            if (result.Failures.Count > 0 || result.ScanErrors.Count > 0 || result.UnknownFiles.Count > 0)
            {
                _log.WarnC($"任务 {_config.Name}：{result.Failures.Count} 个动作失败、{result.ScanErrors.Count} 个目录读不了、{result.UnknownFiles.Count} 个文件暂时读不了，进入重试（第 {_retryIndex + 1} 次）");
                // 只为「读不出来的目录」武装的重试走增量复查（不整树重扫）；
                // 含失败动作的重试走定点重判（v1.7.6），改名失败/超上限时定点准入自然回退全量；
                // 暂时读不了的文件（v1.9）只能全量重判（它们没进失败清单/目录清单）——scanOnly 不成立即回全量
                var scanOnly = result.Failures.Count == 0 && result.ScanErrors.Count > 0 && result.UnknownFiles.Count == 0;
                _retryArmedForActions = !scanOnly && result.Failures.Count > 0;
                ArmRetry(scanErrorsOnly: scanOnly);
            }
            else
            {
                _retryIndex = 0;
                StopRetryTimer();
                _nextRetryHint = "";
                _retryScanErrorsOnly = false;
                _retryArmedForActions = false;
            }
            // 待处理清单只在通道循环线程读写；取消/异常路径不进来（上一轮清单继续有效）
            _pendingScanDirs = result.ScanErrors;
            _pendingFailedActions = result.Failures;
            CompletePass(SyncTaskState.Idle, summary, result, errorDetail: null);
            PassCompleted?.Invoke(this, new PassCompletedEventArgs(summary));
        }
        catch (OperationCanceledException)
        {
            // 通道被取消（Stop/Reload → Dispose）：静默收尾——不算失败、不置错误、不进重试；
            // 已完成动作的基线已在执行中落库，语义保持一致
            _log.Info($"任务 {_config.Name}：通道已取消（任务停止/重载）");
            _snapshots.Reset(_localRoot);   // 取消后快照状态未知：下一次事件通道回退全量重建（v2.0.0 S3）
            _snapshots.Reset(_remoteRoot);
            CompletePass(SyncTaskState.Idle, null, result);
        }
        catch (DirectoryNotFoundException ex)
        {
            // 根目录不可达（断网/盘符掉线）：置 Error，退避重试等待恢复
            _log.ErrorC($"任务 {_config.Name}：根目录不可达", ex);
            _retryArmedForActions = false;   // 通道级错误武装的重试必须全量（确认整棵树恢复）
            _snapshots.Reset(_localRoot);    // 根都不可达：快照作废，恢复后全量重建（v2.0.0 S3）
            _snapshots.Reset(_remoteRoot);
            ArmRetry();   // 先更新重试提示再发布（见上方注释）
            CompletePass(SyncTaskState.Error, null, result, errorDetail: ex.Message);
            RebuildWatchersLater();   // 路径恢复后重挂监听
        }
        catch (Exception ex)
        {
            _log.ErrorC($"任务 {_config.Name}：通道异常", ex);   // v2.1 B1：带编号与完整堆栈
            _retryArmedForActions = false;
            _snapshots.Reset(_localRoot);    // 通道异常后快照状态未知：全量重建（v2.0.0 S3）
            _snapshots.Reset(_remoteRoot);
            ArmRetry();
            // 界面用直白中文，并带上出问题的路径：通道级错误只在详情头部显示一行，用户得知道是哪个目录读不了
            CompletePass(SyncTaskState.Error, null, result, errorDetail: SyncExecutor.DescribeFailure(ex, includePath: true));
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
    /// 历史还原通道（v2.0.0 S2-c）：在通道循环内串行执行（还原期间不跑同步通道）。两种入口：
    /// 文件夹 → 时间点（取「归档时间晚于 AsOf 的最早一份」）或单个指定版本（v2.0.1）。
    /// 每个文件：先把要还原的内容取到临时文件 → 把两端当前内容存档（还原本身可撤销）→ 改名落位、
    /// 时间戳取归档时刻（两端完全一致，下一轮同步按「两端已一致」只补基线）→ 基线按写入结果更新
    /// → 写入路径登记进回声清单。存档失败按 S2-a 阻断该文件的还原（旧版绝不无声丢失）。
    /// </summary>
    private void RunRestorePass(RestoreRequest request)
    {
        lock (_liveGate)
        {
            _liveLog.Clear();
            _liveFailures.Clear();
            _status = _status with { State = SyncTaskState.Syncing };
            _live = _live with
            {
                Phase = Exec.SyncProgressPhase.Execute,
                Total = 0,
                Done = 0,
                Failures = [],
                ScanErrors = [],
                UnknownFiles = [],
                BytesDone = 0,
                BytesTotal = -1,
                CurrentBytesDone = -1,
                CurrentBytesTotal = -1,
                PassStartedUtc = DateTime.UtcNow,
                PassEndedUtc = null,
                ScannedItems = 0,
                CurrentItem = null,
            };
        }
        _inPass = true;
        var result = new SyncPassResult(0, 0, 0, 0, [], [], []) { ConflictDetails = [], Actions = [] };
        CancellationTokenSource cts;
        lock (_gate)
        {
            cts = new CancellationTokenSource();
            _passCts = cts;
        }
        try
        {
            var progress = new PassProgressReporter(this);
            var (restoredResult, canceled) = RestoreVersions(request, cts.Token, progress);
            result = restoredResult;
            lock (_gate)
                _lastFailedRestore = !canceled && result.Failures.Count > 0 ? request : null;
            var summary = SyncPassSummary.From(DateTime.UtcNow, result);
            _log.Info(canceled
                ? $"任务 {_config.Name}：历史还原已取消——{result.ScanNote}"
                : $"任务 {_config.Name}：历史还原完成——{result.ScanNote}");
            CompletePass(SyncTaskState.Idle, summary, result);
            PassCompleted?.Invoke(this, new PassCompletedEventArgs(summary));
        }
        catch (OperationCanceledException)
        {
            CompletePass(SyncTaskState.Idle, null, result);
        }
        catch (Exception ex)
        {
            _log.ErrorC($"任务 {_config.Name}：历史还原失败", ex);
            CompletePass(SyncTaskState.Error, null, result, errorDetail: SyncExecutor.DescribeFailure(ex, includePath: true));
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_passCts, cts)) _passCts = null;
            }
            cts.Dispose();
        }
        FinishLive(result);   // 还原写入登记进回声清单：监听事件按「引擎亲手写入」抑制
        ResetPollPhase();
    }

    private (SyncPassResult Result, bool Canceled) RestoreVersions(
        RestoreRequest request, CancellationToken ct, IProgress<Exec.SyncPassProgress>? progress)
    {
        var versions = request.Single is { } one
            ? new List<History.HistoryStore.HistoryVersion> { one }
            : [.. _history.VersionsAsOf(request.Folder, request.AsOf)];
        var scope = request.Single is { } s
            ? $"单个版本 {s.RelPath}"
            : $"{(request.Folder.Length == 0 ? "整个任务" : request.Folder)} → {request.AsOf:yyyy-MM-dd HH:mm:ss}";
        var log = new List<string>();
        var affected = new List<Exec.AffectedWrite>();
        var failures = new List<Exec.FailedAction>();
        var records = new List<Exec.SyncActionRecord>();
        var restored = 0;
        var processed = 0;
        long bytesDone = 0;
        var canceled = false;
        var startedUtc = DateTime.UtcNow;
        var bytesTotal = versions.Sum(v => v.Bytes);
        log.Add($"历史还原开始：{scope}，{versions.Count} 个文件有待还原");
        progress?.Report(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Execute,
            Total: versions.Count, Done: 0, BytesDone: 0, PassStartedUtc: startedUtc, BytesTotal: bytesTotal));
        foreach (var v in versions)
        {
            // 逐文件检查取消（当前文件完成后停止）：已还原的文件保持已还原（当前内容已存档可撤销），
            // 未轮到的文件保持不动（v2.0.3：还原可取消）
            if (ct.IsCancellationRequested)
            {
                canceled = true;
                break;
            }
            progress?.Report(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Execute,
                Total: versions.Count, Done: processed, Current: v.RelPath, BytesDone: bytesDone,
                PassStartedUtc: startedUtc, BytesTotal: bytesTotal));
            try
            {
                _beforeRestoreFile?.Invoke(v.RelPath);
                // 归档文件可能已被清理（枚举与执行之间）：读不到按该文件失败处理，不拖垮整次还原
                var mtimeUtc = File.GetLastWriteTimeUtc(v.ArchivePath);
                var bytes = new FileInfo(v.ArchivePath).Length;
                var sides = new[] { _localRoot, _remoteRoot };
                var targets = sides.Select(sideRoot => RestoreFullPath(sideRoot, v.RelPath)).ToArray();
                var tmps = targets.Select(t => t + ".datasync-tmp").ToArray();
                // 回滚备份：与临时文件同后缀（*.datasync-tmp 默认被排除规则挡在扫描外），成功后删除
                var backups = targets.Select(t => t + ".restore-old.datasync-tmp").ToArray();
                var oldStates = new (bool Existed, DateTime MtimeUtc)[targets.Length];
                var moved = new bool[targets.Length];
                try
                {
                    // 两端都先把要还原的内容取到临时文件，再去动历史库：下面的存档会触发份数清理，
                    // 这个文件的版本已满时被淘汰的正是「晚于时间点的最早一份」——也就是手里这一份。
                    // 必须两端都取完再存档：否则本地一侧的清理会删掉远程一侧还要读的那一份
                    for (var i = 0; i < targets.Length; i++)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targets[i])!);
                        File.Copy(v.ArchivePath, tmps[i], overwrite: true);
                    }

                    // 动任何一端之前先确认两端都能写（占用/只读在预检阶段就失败，两端都保持原样）
                    for (var i = 0; i < targets.Length; i++)
                    {
                        if (!File.Exists(targets[i])) continue;
                        MakeRestoreTargetWritable(targets[i]);
                        using (new FileStream(targets[i], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                        }
                    }

                    // 两端当前内容都先存档（存档失败即阻断，此时两端都还没改；S2-a 同口径）
                    for (var i = 0; i < targets.Length; i++)
                    {
                        if (!File.Exists(targets[i])) continue;
                        var archive = _history.Archive(sides[i], v.RelPath);
                        if (!archive.Ok)
                            throw new IOException($"历史存档失败，为保护当前版本未还原：{archive.Error}");
                    }

                    // 备份现有内容（回滚用）后落位：两端都成功才算还原成功
                    for (var i = 0; i < targets.Length; i++)
                    {
                        if (!File.Exists(targets[i])) continue;
                        oldStates[i] = (true, File.GetLastWriteTimeUtc(targets[i]));
                        File.Copy(targets[i], backups[i], overwrite: true);
                    }
                    for (var i = 0; i < targets.Length; i++)
                    {
                        File.Move(tmps[i], targets[i], overwrite: true);
                        moved[i] = true;
                        File.SetLastWriteTimeUtc(targets[i], mtimeUtc);
                    }
                    for (var i = 0; i < targets.Length; i++)
                        affected.Add(Exec.AffectedWrite.Written(targets[i], bytes, mtimeUtc));
                }
                catch (Exception ex)
                {
                    // 已落位的一端回滚到原内容：不能出现「本地还原了、远程没还原」的半截状态
                    // （单向 ToLocal 下目标端本地改动会被忽略，两端会长期不一致）
                    string? rollbackError = null;
                    for (var i = 0; i < targets.Length; i++)
                    {
                        if (!moved[i]) continue;
                        try
                        {
                            if (oldStates[i].Existed)
                            {
                                MakeRestoreTargetWritable(targets[i]);
                                File.Move(backups[i], targets[i], overwrite: true);
                                File.SetLastWriteTimeUtc(targets[i], oldStates[i].MtimeUtc);
                            }
                            else
                            {
                                if (File.Exists(targets[i])) File.Delete(targets[i]);
                            }
                        }
                        catch (Exception rex)
                        {
                            rollbackError ??= $"{targets[i]}: {rex.Message}";
                        }
                    }
                    if (rollbackError is not null)
                        throw new IOException($"{ex.Message}；已落位一端回滚失败（{rollbackError}），当前内容仍保存在历史版本中", ex);
                    throw;
                }
                finally
                {
                    // 失败不留半截（同步目录里不落临时文件/备份）
                    foreach (var tmp in tmps)
                        TryDeleteFile(tmp);
                    foreach (var bak in backups)
                        TryDeleteFile(bak);
                }
                _store.Upsert([new FileEntry(v.RelPath, bytes, mtimeUtc, IsDir: false)]);
                records.Add(new Exec.SyncActionRecord(DateTime.UtcNow, "还原", "两端", v.RelPath, bytes, true,
                    Detail: v.ArchivePath,
                    Summary: $"还原（{v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本，写回两端）"));
                restored++;
                processed++;
                bytesDone += bytes;
                log.Add($"还原 {v.RelPath}（{v.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本）→ 两端已一致");
                progress?.Report(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Execute,
                    Total: versions.Count, Done: processed, LogLine: log[^1], BytesDone: bytesDone,
                    PassStartedUtc: startedUtc, BytesTotal: bytesTotal));
            }
            catch (Exception ex)
            {
                var reason = $"还原 {v.RelPath} 失败：{SyncExecutor.DescribeFailure(ex)}";
                var failure = new Exec.FailedAction(new ActionItem(ActionKind.CopyToLocal, v.RelPath), reason,
                    SyncExecutor.DescribeAdvice(ex));
                failures.Add(failure);
                processed++;
                log.Add(reason + "，该文件保持不动");
                progress?.Report(new Exec.SyncPassProgress(Exec.SyncProgressPhase.Execute,
                    Total: versions.Count, Done: processed, LogLine: log[^1], Failure: failure,
                    BytesDone: bytesDone, PassStartedUtc: startedUtc, BytesTotal: bytesTotal));
            }
        }
        if (canceled)
            log.Add($"历史还原已取消：已还原 {restored} 个文件，其余文件保持不动");
        else
            log.Add($"历史还原结束：{restored} 个文件已还原，{failures.Count} 个失败（保持不动），其余文件没有晚于该时间点的归档、保持不动");
        var result = new SyncPassResult(0, 0, 0, 0, failures, log, AffectedFiles: affected, ScannedEntries: versions.Count)
        {
            ConflictDetails = [],
            Actions = records,
            ScanNote = canceled
                ? $"历史还原已取消：已还原 {restored} 个文件"
                : request.Single is null
                    ? $"历史还原：{restored} 个文件 → {request.AsOf:yyyy-MM-dd HH:mm:ss}"
                    : $"历史还原：{restored} 个文件（{request.Single.ArchivedAt:yyyy-MM-dd HH:mm:ss} 的版本）",
        };
        return (result, canceled);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清不掉的临时文件按同步排除规则（*.datasync-tmp）不会被同步，留给下一次清理
        }
    }

    /// <summary>还原落位路径（与引擎 FullPath 同口径：相对路径统一 '/'，落盘展开分隔符）。</summary>
    private static string RestoreFullPath(string root, string rel)
        => Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));

    private static void MakeRestoreTargetWritable(string path)
    {
        var attr = File.GetAttributes(path);
        if (attr.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
    }

    /// <summary>
    /// 增量复查通道（v1.7.5）：重试到期且待处理的只有「读不出来的目录」时，不再整树重扫——
    /// 逐个试探这些目录是否恢复可读（每个目录一次读取，毫秒级）。仍读不了 → 发布最新原因、按退避继续；
    /// 全部恢复（或已被删除）→ 立即接一轮全量通道补齐落下的同步。等待期间的普通变更不受影响：
    /// 复查故意不重置轮询相位（否则监听不可用的网盘上，兜底对账会被 5秒→15秒→45秒 的复查无限推迟）。
    /// 复查只读不写：不发布完成摘要（「上次同步」不被复查轮刷新）、不替换回声索引（上一轮写入的回声抑制继续生效）。
    /// </summary>
    private void RunProbePass()
    {
        // 通道开始快照：与全量通道同帧置位（Syncing + Scan），UI 看到一致的状态
        lock (_liveGate)
        {
            _liveLog.Clear();
            _liveFailures.Clear();
            _status = _status with { State = SyncTaskState.Syncing };
            _live = _live with
            {
                Phase = Exec.SyncProgressPhase.Scan,
                Failures = [],
                ScanErrors = [],
                UnknownFiles = [],
                BytesDone = 0,
                BytesTotal = -1,
                CurrentBytesDone = -1,
                CurrentBytesTotal = -1,
                PassStartedUtc = DateTime.UtcNow,
                PassEndedUtc = null,
                ScannedItems = 0,
                CurrentItem = null,
            };
        }
        _inPass = true;   // 复查期间的监听事件照旧登记，收尾时按上一轮的回声索引裁决
        var result = new SyncPassResult(0, 0, 0, 0, [], []) { ConflictDetails = [], Actions = [] };
        CancellationTokenSource cts;
        lock (_gate)
        {
            cts = new CancellationTokenSource();
            _passCts = cts;   // Stop/Dispose 经此取消复查（_gate 内读写）
        }
        try
        {
            var still = _probeRunner(_pendingScanDirs, cts.Token);
            if (still.Count > 0)
            {
                var log = new List<string>
                {
                    $"重试复查：{still.Count} 个目录仍读不了，继续等待（退避节奏 5秒→15秒→45秒→5分钟）",
                };
                foreach (var e in still.Take(MaxLoggedScanErrors))
                    log.Add($"【{(e.OnLocalSide ? "本地" : "远程")}】{e.RelPath} — {e.Reason}");
                _log.WarnC($"任务 {_config.Name}：重试复查——{still.Count} 个目录仍读不了，继续退避（第 {_retryIndex + 1} 次复查）");
                _retryArmedForActions = false;
                ArmRetry(scanErrorsOnly: true);
                result = result with { ScanErrors = still, LogEntries = log };
                CompletePass(SyncTaskState.Idle, summary: null, result);   // 不带摘要：「上次同步」不被复查轮刷新
            }
            else
            {
                _log.Info($"任务 {_config.Name}：读不了的目录已恢复，立即开始全量同步");
                _pendingScanDirs = [];
                _pendingFailedActions = [];
                _retryArmedForActions = false;
                lock (_gate) { _fullPassDue = true; Pulse(); }   // 立即接全量：恢复后的落盘由全量通道完成
            }
        }
        catch (OperationCanceledException)
        {
            // 复查被取消（Stop/Reload → Dispose）：静默收尾，同全量通道的取消语义
            _log.Info($"任务 {_config.Name}：复查已取消（任务停止/重载）");
            CompletePass(SyncTaskState.Idle, null, result);
        }
        catch (Exception ex)
        {
            // 兜底与 RunOnePass/RunTargetedRetryPass 对齐（v1.8.1）：复查路径上白名单外的文件系统
            // 异常（路径格式损坏等）若逃出会杀死 PassLoop 后台线程 → 整个进程随之终止。置错误状态
            // 按退避继续走全量（复查级错误需确认整棵树恢复），绝不让线程带着未处理异常死亡。
            _log.ErrorC($"任务 {_config.Name}：复查异常", ex);
            _retryArmedForActions = false;
            ArmRetry();
            CompletePass(SyncTaskState.Error, null, result, errorDetail: SyncExecutor.DescribeFailure(ex, includePath: true));
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_passCts, cts)) _passCts = null;
            }
            cts.Dispose();
        }
        FinishLive(result, publishEcho: false);
        // 故意不调 ResetPollPhase（理由见方法注释）
    }

    /// <summary>
    /// 定点重试通道（v1.7.6）：上一轮失败的动作只重新核实/重判/重执行那些路径，不整树重扫。
    /// 与增量复查共用「只武装于自动重试、手动/事件/轮询触发仍走全量」的准入；通道级错误
    /// （根目录不可达等）武装的重试不走定点（要确认整棵树是否恢复）。改名失败/超过上限时
    /// PassLoop 不会分流到本方法（回退全量）。
    /// </summary>
    private void RunTargetedRetryPass()
    {
        // 通道开始快照：与全量通道同帧置位（Syncing + Scan），UI 看到一致的状态
        lock (_liveGate)
        {
            _liveLog.Clear();
            _liveFailures.Clear();
            _status = _status with { State = SyncTaskState.Syncing };
            _live = _live with
            {
                Phase = Exec.SyncProgressPhase.Scan,
                Failures = [],
                ScanErrors = [],
                UnknownFiles = [],
                BytesDone = 0,
                BytesTotal = -1,
                CurrentBytesDone = -1,
                CurrentBytesTotal = -1,
                PassStartedUtc = DateTime.UtcNow,
                PassEndedUtc = null,
                ScannedItems = 0,
                CurrentItem = null,
            };
        }
        _inPass = true;   // 重试期间的监听事件照旧登记，收尾时按回声索引裁决
        var result = new SyncPassResult(0, 0, 0, 0, [], []) { ConflictDetails = [], Actions = [] };
        CancellationTokenSource cts;
        lock (_gate)
        {
            cts = new CancellationTokenSource();
            _passCts = cts;   // Stop/Dispose 经此取消重试（_gate 内读写）
        }
        try
        {
            result = _retryRunner(new SyncPassOptions
            {
                VerifyAfterCopy = _config.VerifyAfterCopy,
                History = _config.EnableHistory ? _history : null,
                Progress = new PassProgressReporter(this),
                Cancel = cts.Token,
                SpeedLimitBytesPerSecond = _config.SpeedLimitKBps > 0 ? _config.SpeedLimitKBps * 1024L : null,
            }, _pendingFailedActions, _pendingScanDirs);

            var cleared = result.Failures.Count == 0 && result.ScanErrors.Count == 0;
            var published = cleared || result.Actions is { Count: > 0 };   // 干了活或全部解决才发布摘要（「上次同步」不被纯等待轮刷新）
            if (result.UnknownFileCount > 0)
                _log.Info($"任务 {_config.Name}：定点重试中 {result.UnknownFileCount} 个文件仍读不到现状，本轮未动，继续退避");
            if (cleared)
            {
                _log.Info($"任务 {_config.Name}：定点重试完成，失败动作已清零");
                _retryIndex = 0;
                StopRetryTimer();
                _nextRetryHint = "";
                _retryScanErrorsOnly = false;
                _retryArmedForActions = false;
            }
            else
            {
                var scanOnly = result.Failures.Count == 0 && result.ScanErrors.Count > 0;
                _log.WarnC($"任务 {_config.Name}：定点重试后仍有 {result.Failures.Count} 个动作失败、{result.ScanErrors.Count} 个目录读不了，继续退避（第 {_retryIndex + 1} 次）");
                _retryArmedForActions = !scanOnly;
                ArmRetry(scanErrorsOnly: scanOnly);
            }
            _pendingFailedActions = result.Failures;
            _pendingScanDirs = result.ScanErrors;
            CompletePass(SyncTaskState.Idle,
                published ? SyncPassSummary.From(DateTime.UtcNow, result) : null, result, errorDetail: null);
            if (published)
            {
                var summary = SyncPassSummary.From(DateTime.UtcNow, result);
                PassCompleted?.Invoke(this, new PassCompletedEventArgs(summary));
            }
        }
        catch (OperationCanceledException)
        {
            // 定点重试被取消（Stop/Reload → Dispose）：静默收尾，同全量通道的取消语义
            _log.Info($"任务 {_config.Name}：定点重试已取消（任务停止/重载）");
            CompletePass(SyncTaskState.Idle, null, result);
        }
        catch (Exception ex)
        {
            _log.ErrorC($"任务 {_config.Name}：定点重试异常", ex);   // v2.1 B1：带编号与完整堆栈
            _retryArmedForActions = false;   // 异常后下一次重试走全量（重新确认整体状况）
            ArmRetry();
            CompletePass(SyncTaskState.Error, null, result, errorDetail: SyncExecutor.DescribeFailure(ex, includePath: true));
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_passCts, cts)) _passCts = null;
            }
            cts.Dispose();
        }
        FinishLive(result, publishEcho: result.AffectedFiles is { Count: > 0 });   // 有写入才替换回声索引（只读复查保留旧索引）
        // 故意不调 ResetPollPhase（同增量复查：退避期间不推迟兜底对账）
    }

    /// <summary>
    /// 轮询相位重置。没有它，通道耗时超过轮询间隔时 _pollDue 恒为真，
    /// 下一轮紧贴着开跑 → 大目录任务 100% 占空比持续扫描（网络盘常驻高负载）。
    /// 先重置计时器（之后至少等满一个间隔），再丢弃通道运行期间已置位的旗标。
    /// </summary>
    private void ResetPollPhase()
    {
        var interval = TimeSpan.FromSeconds(
            CurrentPollIntervalSec = EffectivePollIntervalSec(WatchersProvenAlive, Math.Max(1, _config.PollIntervalSec), _config.IncrementalSync));
        try
        {
            // 同 FinishLive：Stop 超时路径下计时器可能已被 Teardown Dispose（v1.9 硬化）
            _pollTimer?.Change(interval, interval);
        }
        catch (ObjectDisposedException)
        {
        }
        lock (_gate)
        {
            _pollDue = false;
        }
    }

    // ---------- 监听 ----------

    private void StartWatchers()
    {
        // （重）挂载时重置「监听被证明可用」：重新挂上的监听在收到事件前不算数
        Volatile.Write(ref _localAlive, 0);
        Volatile.Write(ref _remoteAlive, 0);
        TryStartWatcher(_localRoot, ref _localWatcher, isLocal: true);
        TryStartWatcher(_remoteRoot, ref _remoteWatcher, isLocal: false);
    }

    private void TryStartWatcher(string path, ref FileSystemWatcher? watcher, bool isLocal)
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
            FileSystemEventHandler onFs = (_, e) => OnFsEvent(isLocal, e);
            watcher.Created += onFs;
            watcher.Changed += onFs;
            watcher.Deleted += onFs;
            watcher.Renamed += (_, e) => OnFsEvent(isLocal, e);
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            // 监听挂不上（部分网盘映射盘符不支持）→ 靠周期对账兜底
            _log.WarnC($"任务 {_config.Name}：无法监听 {path}，依赖轮询兜底", ex);
        }
    }

    private void OnFsEvent(bool isLocal, FileSystemEventArgs e)
    {
        // 收到任何事件都证明该侧监听可用（对账间隔自适应的依据），回声事件同样算证明
        if (isLocal) Volatile.Write(ref _localAlive, 1);
        else Volatile.Write(ref _remoteAlive, 1);
        // FSW 事件路径保留任务根里原有的分隔符写法、自身插入的分隔符固定是反斜杠——
        // 根路径含正斜杠（手写 tasks.json 的常见写法）时事件路径是「C:/dir\name」混合体，
        // 与回声索引键比对不上 → 每轮有写入的同步之后必跟一轮空扫描。统一规范化成反斜杠再走判定
        var path = e.FullPath.Replace('/', Path.DirectorySeparatorChar);
        // Changed 只对「现存的文件」有意义，其余一律忽略：
        // ① 目录的 Changed（元数据/内容时间戳）不参与同步——目录只看存在性（与比对器同口径），
        //    其变化必然伴随 Created/Deleted/Renamed 事件，需要响应的都在那里面。实测启用监听时
        //    Windows 会对已存在的子目录补发 Changed（按真实改动处理=带子目录的任务启动后必跟
        //    一轮空的全量扫描，v1.7.5 诊断锁定）；
        // ② 「存在但 stat 不出」的拒绝目录同理（目录元数据无同步意义；实测正斜杠根下 FSW 会对
        //    它补发 Changed，Directory.Exists 对它返回 false，按「存在才忽略」会漏网）；
        // ③ 已删除文件的尾随 Changed 不带信息——删除本身由 Deleted 事件裁决（回声元数据核实
        //    会把「用户删了刚同步的文件」判成真实改动，不在这里补）。
        if (e.ChangeType == WatcherChangeTypes.Changed && !File.Exists(path))
            return;
        // 增量扫描标脏（v2.0.0 S3；v2.0.1 收敛成静态规则 MarkEventDirty）：任何非忽略事件把条目父目录
        // 标脏，改名事件连旧父目录一起。回声事件也标——引擎写入的目录收尾时还会按受影响清单再标一次
        // （不依赖事件的到达时序），重复标脏只是多扫一个目录，换来「绝不漏」的保守口径。
        // 增量关闭的任务不标：快照不参与任何通道，标脏只会在内存里无限累积
        if (_config.IncrementalSync)
        {
            MarkEventDirty(_snapshots, _localRoot, _remoteRoot, isLocal, path,
                e is RenamedEventArgs renamed ? renamed.OldFullPath : null);
        }
        if (IsEcho(path)) return;   // 上一轮自己写入的路径：忽略回声
        if (_inPass)
        {
            // 通道进行中的事件无法当场判回声（受影响清单收尾才发布）：登记路径，
            // 由 FinishLive 用新发布的回声索引逐个裁决——回声丢弃、真实改动照常触发。
            // 上限 1 万条：首轮海量自身写入时不再逐条登记（超限部分靠轮询兜底；
            // v1.7.6 起收尾只对已登记部分做回声采样判定，不再把「溢出」一律当真实改动多跑一轮全量）
            lock (_pendingGate)
            {
                if (_pendingFsEvents.Count < 10_000) _pendingFsEvents.Add(path);
            }
            return;
        }
        // 防抖：每次事件把静默计时器往后推，静默期满触发一轮通道；但持续写入不得饿死触发——
        // 静默期最长等 MaxDebounceWait，到点立即武装（写入间隔小于防抖的文件也能被及时看见）
        lock (_gate)
        {
            if (!_running) return;
            var now = DateTime.UtcNow;
            if (!_debounceArmed)
                _debounceDeadlineUtc = now + MaxDebounceWait;   // 新一段静默期：死线从首个事件起算
            _debounceArmed = true;
            var quiet = TimeSpan.FromMilliseconds(Math.Max(50, _config.DebounceMs));
            var remaining = _debounceDeadlineUtc - now;
            _debounceTimer?.Change(quiet < remaining ? quiet : (remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining),
                Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>事件路径是否为自身写入的回声：先按路径判定「疑似」，再核实磁盘元数据。
    /// v1.7.4：只按路径吞会把用户对「刚同步文件」的修改/删除无限吞掉（元数据核实后对得上才是回声）。</summary>
    private bool IsEcho(string fullPath)
    {
        var idx = Volatile.Read(ref _echo);
        if (!idx.MightBeEcho(fullPath))
            return false;
        if (idx.UnderDeletedSubtree(fullPath))
            return true;   // 本轮已删子树的尾随事件：不存在用户改动的可能
        if (!idx.TryGetWrite(fullPath, out var write))
        {
            // 受影响目录之下出现的新路径：引擎没亲手写过它——现在还在就是用户新建的
            try { return !Directory.Exists(fullPath) && !File.Exists(fullPath); }
            catch { return false; }   // 判不了按真实改动放行
        }
        return !ChangedSinceWrite(fullPath, write);
    }

    /// <summary>磁盘现状与引擎写入时的期望元数据是否不再吻合（= 用户动过，真实改动）。
    /// 2 秒容差与比对器一致；stat 不出（占用/断线）按真实改动处理——宁可多跑一轮，不吞真实改动。</summary>
    internal static bool ChangedSinceWrite(string fullPath, Exec.AffectedWrite write)
    {
        try
        {
            if (!write.ExpectsExist)
                return false;   // tmp 改名离开/已删除：应当不存在 → 不是改动
            if (write.IsDir)
                return !Directory.Exists(fullPath);   // 引擎建的目录仍在 → 回声；没了 → 用户删了
            if (write.Size < 0)
                return false;   // 元数据未知（旧语义回退）：按回声处理
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
                return true;   // 引擎刚写的文件没了：用户删了
            return fi.Length != write.Size
                || Math.Abs((fi.LastWriteTimeUtc - write.MtimeUtc).Ticks) > TimeSpan.FromSeconds(2).Ticks;
        }
        catch
        {
            return true;
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _log.WarnC($"任务 {_config.Name}：监听中断（缓冲溢出或连接断开），触发全量对账");
        _snapshots.MarkAllDirty(_localRoot);   // 事件可能整段丢失：快照不可信，回退全量（v2.0.0 S3）
        _snapshots.MarkAllDirty(_remoteRoot);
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
                    // （PhaseTotal：全量内容校验带上候选总数，界面显示「已校验 N/M」）
                    owner._live = owner._live with
                    {
                        Phase = e.Phase,
                        ScannedItems = e.ScannedItems >= 0 ? e.ScannedItems : owner._live.ScannedItems,
                        PhaseTotal = e.Total,
                        CurrentItem = null,
                        BytesTotal = -1,
                        CurrentBytesDone = -1,
                        CurrentBytesTotal = -1,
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
                    if (owner._liveFailures.Count > MaxLiveFailures)
                        owner._liveFailures.RemoveRange(0, owner._liveFailures.Count - MaxLiveFailures);
                }
                owner._live = new LiveProgress(Exec.SyncProgressPhase.Execute,
                    e.Total, e.Done, e.Current, owner._liveLog.ToArray(), owner._liveFailures.ToArray(),
                    owner._nextRetryHint, Math.Max(0, e.BytesDone), e.PassStartedUtc, e.PassEndedUtc,
                    LastConflicts: owner._live.LastConflicts,
                    Totals: owner._totals,
                    BytesUp: owner._live.BytesUp,
                    BytesDown: owner._live.BytesDown,
                    ScanErrors: owner._live.ScanErrors,
                    BytesTotal: e.BytesTotal,
                    CurrentBytesDone: e.CurrentBytesDone,
                    CurrentBytesTotal: e.CurrentBytesTotal);
            }
        }
    }

    /// <summary>
    /// 通道收尾快照：live 定稿（Phase=Idle、保留上轮计数/扫描总数/起止时间供 UI 查看）与状态切换
    /// 在同一锁内发布——UI 永远看到一致的 (状态, 阶段)，不再出现「状态=空闲但阶段=扫描中」。
    /// </summary>
    private void CompletePass(SyncTaskState endState, SyncPassSummary? summary, SyncPassResult result,
        string? errorDetail = null)
    {
        lock (_liveGate)
        {
            // 空轮（例行对账/回声轮无任何动作）：不得冲掉「最近一次有动作的轮次」的展示——
            // 摘要/动作清单/字节速率/进度计数/时间戳原样保留，只把阶段收尾到 Idle
            // （v1.4.1 保住了累计计数，但面板快照仍被空轮覆盖：实测同步 20 个文件 3 秒后面板变「复制 0」）。
            // 但「史上从未有过动作」的 runner（首轮即空轮，如启动时两端已一致）必须照常发布零摘要，
            // 否则 LastSummary 恒为 null，等摘要的上层逻辑会永远等不到。
            var hasActions = result.Copied > 0 || result.Deleted > 0 || result.Renamed > 0
                || result.ConflictDetails is { Count: > 0 } || result.Failures.Count > 0
                || result.ScanErrors.Count > 0 || result.UnknownFiles.Count > 0   // v1.9：未知文件轮不算空轮（要上行清单与待重试计数）
                || result.ScanNote is not null;   // v2.0.0：校验/还原/增量说明通道「零动作但做了事」，摘要必须发布（否则说明被上一轮顶掉）
            if (!hasActions && _status.LastSummary is not null)
            {
                _live = _live with
                {
                    Phase = Exec.SyncProgressPhase.Idle,
                    CurrentItem = null,
                    BytesTotal = _live.BytesDone,   // v2.1 B3：收尾定稿——已完成即总量
                    CurrentBytesDone = -1,
                    CurrentBytesTotal = -1,
                };
                // 通道正常完成且已无任何待处理项：上一轮的待重试计数必须清零（目录恢复后的重试轮往往就是
                // 这种空轮——不清的话已解决的问题一直显示「N 项待重试」）。异常/取消路径 summary 为 null，不动计数
                var lastSummary = _status.LastSummary;
                if (summary is not null && lastSummary.Failed > 0)
                    lastSummary = lastSummary with { Failed = 0 };
                _status = _status with { State = endState, LastError = errorDetail, LastSummary = lastSummary };
                return;
            }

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
                BytesDown: result.DownBytes,
                ScanErrors: result.ScanErrors.TakeLast(MaxLiveFailures).ToArray(),   // 展示清单有上限；待重试计数走摘要，不受截断
                UnknownFiles: result.UnknownFiles.TakeLast(MaxLiveFailures).ToArray(),   // v1.9：未知文件清单上行详情面板
                BytesTotal: _live.BytesDone,   // v2.1 B3：收尾定稿——已完成即总量
                CurrentBytesDone: -1,
                CurrentBytesTotal: -1);
            _status = new SyncTaskStatus(endState,
                summary?.CompletedAtUtc ?? _status.LastPassAtUtc,
                summary ?? _status.LastSummary,
                _live,
                errorDetail);   // 成功轮传 null 清空；错误轮携带原因（详情头部展示）
        }
    }

    /// <summary>通道收尾：发布受影响路径索引、对进行中登记的事件逐路径裁决、按需解除/保留防抖
    /// （live/状态已在 CompletePass 原子发布）。增量复查通道传 publishEcho: false——复查只读不写，
    /// 保留上一轮的回声索引，其登记的监听事件照旧按旧索引裁决。</summary>
    private void FinishLive(SyncPassResult result, bool publishEcho = true)
    {
        // 引擎写入过的目录先标脏（在任何收尾动作之前）：下一轮增量必须重扫它们，
        // 不能等这些写入的监听事件——事件晚于下一轮通道到达时，对端目录的快照就是旧的
        if (_config.IncrementalSync)
            MarkWrittenDirty(_snapshots, _localRoot, _remoteRoot, result.AffectedFiles);
        if (publishEcho)
        {
            var echo = EchoIndex.From(result.AffectedFiles ?? []);
            Volatile.Write(ref _echo, echo);
        }
        List<string> pending;
        lock (_pendingGate)
        {
            pending = [.. _pendingFsEvents];
            _pendingFsEvents.Clear();
        }
        // 本轮自身写入引发的回声事件已在收尾前武装了防抖定时器（当时无法判回声）：
        // 全部是回声（路径命中且元数据仍吻合）→ 解除定时器（v1.7.0 前每轮真实同步后约 1 秒必跟一轮全量空扫描）；
        // 存在真实改动（含用户对刚写入路径的修改/删除——元数据核实不过）→ 保留防抖，到点照常触发。
        // 登记溢出（首轮 60 万写入必然发生）不再一律按真实改动：对已登记部分做回声采样判定即可，
        // 采样外的极端尾部改动由周期对账兜底（v1.7.6 前溢出=必跟一轮全量，首轮之后的空扫描防不胜防）。
        var hasRealChange = PendingHasRealChange(pending, IsEcho);
        _inPass = false;
        lock (_gate)
        {
            _passRequested = false;
            _debounceArmed = hasRealChange;
            if (hasRealChange)
                _debounceDeadlineUtc = DateTime.UtcNow + MaxDebounceWait;
            try
            {
                // Stop 超时（IO 卡死 >10 秒）路径下 TeardownTimersAndWatchers 可能已 Dispose 本计时器：
                // ObjectDisposedException 不得逃出杀死 PassLoop 线程（v1.9 硬化，与复查兜底同一防线）
                _debounceTimer?.Change(
                    hasRealChange ? TimeSpan.FromMilliseconds(Math.Max(50, _config.DebounceMs)) : Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>对已登记的待裁决事件做回声采样判定（纯函数，测试锁定）：存在非回声事件=有真实改动。</summary>
    internal static bool PendingHasRealChange(IEnumerable<string> pending, Func<string, bool> isEcho)
        => pending.Any(p => !isEcho(p));

    // ---------- 重试 ----------

    private void ArmRetry(bool scanErrorsOnly = false)
    {
        var delay = _retryDelays[Math.Min(_retryIndex, _retryDelays.Length - 1)];
        _retryIndex++;
        _nextRetryHint = $"将于 {delay.TotalSeconds:0} 秒后自动重试（退避节奏 5秒→15秒→45秒→5分钟）";   // 失败动作与读不出来的目录共用
        _retryScanErrorsOnly = scanErrorsOnly;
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

}
