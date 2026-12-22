using System.Collections.Concurrent;
using DataSys.Core.Config;
using DataSys.Core.History;
using DataSys.Core.Logging;

namespace DataSys.Core.Runtime;

/// <summary>
/// 多任务编排：按 tasks.json 管理全部 SyncTaskRunner；Reload 停掉移除/禁用的任务、启动新增/启用的任务，
/// 状态库目录按任务名散列隔离。线程安全。
/// </summary>
public sealed class SyncOrchestrator : IDisposable
{
    private readonly string _configPath;
    private readonly string _stateDir;
    private readonly ISyncLogger _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, SyncTaskRunner> _runners = [];   // key = 任务名
    private readonly Dictionary<string, string> _taskErrors = new(StringComparer.OrdinalIgnoreCase);   // v2.0.3：无法启动的任务及原因（界面展示）

    public SyncOrchestrator(string configPath, string stateDir, ISyncLogger? logger = null)
    {
        _configPath = configPath;
        _stateDir = stateDir;
        _log = logger ?? new FileSyncLogger(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(stateDir))!, "logs"));
    }

    public IReadOnlyList<SyncTaskRunner> Tasks
    {
        get { lock (_gate) return [.. _runners.Values]; }
    }

    /// <summary>任意任务完成一轮通道时触发（摘要转发，供托盘气泡等 UI 使用）。</summary>
    public event EventHandler<PassCompletedEventArgs>? PassCompleted;

    /// <summary>测试接缝：替换 runner 构造（注入卡住的通道验证锁语义等）。生产代码不得设置。</summary>
    internal static Func<SyncTaskConfig, string, SyncTaskRunner>? RunnerFactoryOverride;

    public SyncTaskRunner? Find(string name)
    {
        lock (_gate) return _runners.GetValueOrDefault(name);
    }

    /// <summary>最近一次启动/重载时该任务未能启动的原因（配置无效或启动异常）；正常启动/禁用为 null。
    /// v2.0.3：主窗体据此在任务行显示「配置错误/启动失败」并在详情面板展示具体原因。</summary>
    public string? GetTaskError(string name)
    {
        lock (_gate) return _taskErrors.GetValueOrDefault(name);
    }

    public void StartAll()
    {
        List<SyncTaskConfig> configs;
        lock (_gate) configs = TaskConfigStore.Load(_configPath);

        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // v2.0.3：大小写不敏感（Windows 上历史目录/文件夹同名，任务名只差大小写会共用历史目录）
        foreach (var config in configs)
        {
            if (!config.Enabled) continue;
            // v2.0.2：Core 统一校验（手写/损坏 tasks.json 不得绕过）——非法配置跳过并记日志，
            // 不得因单个任务配置错误抛异常中断其余任务启动
            var error = TaskConfigValidator.Validate(config);
            if (error is not null)
            {
                var reason = $"配置无效：{error}";
                _log.Warn($"任务「{config.Name}」配置无效，已跳过：{error}");
                errors[config.Name ?? ""] = reason;
                continue;
            }
            var normalized = TaskConfigValidator.Normalize(config);
            // 重名防线（v1.8.1；v2.0.3 起大小写不敏感）：字典键冲突的第二个任务此前被静默跳过（连日志都没有），
            // 用户看到「任务在列表里却永远不同步」。这里至少把事实写进日志；界面入口另有校验拦截。
            if (!seen.Add(normalized.Name))
            {
                _log.Warn($"配置里有重名任务「{normalized.Name}」（重名按大小写不敏感判断），只启动第一个，其余同名任务已忽略（请检查 tasks.json）");
                continue;
            }
            SyncTaskRunner? created = null;
            try
            {
                lock (_gate)
                {
                    if (_runners.ContainsKey(normalized.Name)) continue;
                    created = CreateRunner(normalized);
                    _runners[normalized.Name] = created;
                    created.Start();
                }
            }
            catch (Exception ex)
            {
                // 单任务启动失败（路径格式/状态库损坏等）只跳过该任务，其余照常
                _log.Error($"任务「{normalized.Name}」启动失败，已跳过：{ex.Message}");
                errors[normalized.Name] = $"启动失败：{ex.Message}";
                lock (_gate)
                {
                    if (created is not null && ReferenceEquals(_runners.GetValueOrDefault(normalized.Name), created))
                        _runners.Remove(normalized.Name);
                }
                try { created?.Dispose(); } catch { /* 清理尽力而为 */ }
            }
        }
        lock (_gate)
        {
            _taskErrors.Clear();
            foreach (var kv in errors) _taskErrors[kv.Key] = kv.Value;
        }
        _log.Info($"编排器启动：共 {configs.Count} 个任务，启用 {configs.Count(c => c.Enabled)} 个");
    }

    /// <summary>配置变更后调用：停掉已移除/禁用的任务，按最新配置重建其余任务。</summary>
    public void Reload()
    {
        List<SyncTaskConfig> configs;
        lock (_gate) configs = TaskConfigStore.Load(_configPath);
        // 只有通过校验的启用配置才算活跃（非法任务在 StartAll 里会跳过并记日志）；
        // 归一化后再比较，避免手写越界值每次重载都被判「配置变了」
        var latestByName = new Dictionary<string, SyncTaskConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var config in configs)
        {
            if (!config.Enabled) continue;
            if (TaskConfigValidator.Validate(config) is not null) continue;
            var normalized = TaskConfigValidator.Normalize(config);
            latestByName.TryAdd(normalized.Name, normalized);
        }

        // 停掉不再活跃的任务与需要重建的任务（配置内容变化也走重建，简单可靠）。
        // 锁内只摘除字典项（Find/Tasks 立即看不到它们），Dispose 放到锁外——
        // runner.Dispose 含最长 10 秒的通道 Join，在锁内做会让界面每秒的轮询跟着卡死（v1.7.6）
        List<SyncTaskRunner> toDispose;
        lock (_gate)
        {
            toDispose = [];
            foreach (var runner in _runners.Values.ToList())
            {
                if (!latestByName.TryGetValue(runner.Name, out var latest) || latest != runner.Config)
                {
                    _runners.Remove(runner.Name);
                    toDispose.Add(runner);
                }
            }
        }
        foreach (var runner in toDispose)
            runner.Dispose();
        StartAll();
        _log.Info("编排器重载完成");
    }

    /// <summary>任务名的稳定库戳（SHA-256 前 8 个十六进制字符）。
    /// 旧实现用 string.GetHashCode()——.NET Core 每进程随机，重启即换空库：
    /// 单向模式把目标端已有文件全部另存冲突副本再重拷，双向模式复活停机期间的删除。</summary>
    public static string StableDbStamp(string taskName)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(taskName)))[..8];

    /// <summary>任务名的文件名安全化（状态库与历史目录共用口径）。</summary>
    internal static string SafeName(string taskName)
        => string.Concat(taskName.Select(c => char.IsLetterOrDigit(c) ? c : '_'));

    /// <summary>状态库稳定路径：安全化任务名 + SHA-256 前 8 位稳定戳（跨重启落在同一文件上）。</summary>
    private string StableDbPath(string taskName)
        => Path.Combine(_stateDir, $"{SafeName(taskName)}-{StableDbStamp(taskName)}.db");

    private SyncTaskRunner CreateRunner(SyncTaskConfig config)
    {
        // 任务名做文件名安全化 + 稳定戳，避免重名/非法字符冲突；跨进程重启必须落在同一个文件上
        var db = StableDbPath(config.Name);
        AdoptLegacyDb(db, SafeName(config.Name));
        var runner = RunnerFactoryOverride is { } factory ? factory(config, db) : new SyncTaskRunner(config, db, _log);
        runner.PassCompleted += (_, e) => PassCompleted?.Invoke(this, e);
        return runner;
    }

    /// <summary>
    /// 任务改名后迁移状态库与历史目录（v1.9）：稳定库名随任务名变，旧实现改名=基线作废——
    /// 首轮全量重扫重哈希（大树要几十分钟），只能靠首次同步内容比对兜底不丢数据。
    /// 迁移后基线与历史原样续用。必须在 Reload 前的后台链上调用：旧 runner 的 sqlite 连接池
    /// 会锁库文件，这里先摘除并 Dispose（含 ClearPool）再移动。目标库已存在（此前建过同名任务
    /// 又删除过）时跳过迁移绝不覆盖，返回 false；其余情况返回 true。
    /// </summary>
    public bool RenameTaskState(string oldName, string newName)
    {
        if (oldName == newName) return false;

        // 1) 摘除旧 runner 并释放（Dispose 含最长 10 秒通道 Join + 连接池清空，锁外执行不卡 UI）
        SyncTaskRunner? runner;
        lock (_gate)
        {
            if (_runners.TryGetValue(oldName, out runner))
                _runners.Remove(oldName);
        }
        runner?.Dispose();

        // 2) 迁移状态库（稳定名）；旧库不存在（从未同步过）视为已迁移
        var moved = true;
        var oldDb = StableDbPath(oldName);
        var newDb = StableDbPath(newName);
        if (File.Exists(oldDb))
        {
            if (File.Exists(newDb))
            {
                _log.Warn($"任务改名「{oldName}」→「{newName}」：目标状态库已存在（可能建过同名任务），跳过迁移，新任务按首轮建立基线");
                moved = false;
            }
            else
            {
                File.Move(oldDb, newDb);
                foreach (var sidecar in new[] { oldDb + "-wal", oldDb + "-shm" })
                    if (File.Exists(sidecar))
                        try { File.Delete(sidecar); } catch { /* 残留无害 */ }
            }
        }

        // 3) 迁移历史目录（state/history/任务名）；目标已存在时两份都保留（历史绝不覆盖）
        var historyRoot = Path.Combine(_stateDir, "history");
        var oldDir = Path.Combine(historyRoot, HistoryStore.HistoryDirName(oldName));
        var newDir = Path.Combine(historyRoot, HistoryStore.HistoryDirName(newName));
        if (Directory.Exists(oldDir))
        {
            if (Directory.Exists(newDir))
                _log.Warn($"任务改名「{oldName}」→「{newName}」：目标历史目录已存在，两份历史都保留在 {historyRoot} 下");
            else
                Directory.Move(oldDir, newDir);
        }

        _log.Info($"任务改名「{oldName}」→「{newName}」：状态库与历史已迁移，基线续用无需重新全量");
        return moved;
    }

    /// <summary>
    /// 旧版（≤1.6.0）的库文件名是进程随机哈希，每次启动都会留下孤儿库。
    /// 升级首次启动时，把同任务的旧库（按修改时间最新的一份）迁移到稳定名，基线得以延续；
    /// 其余历史孤儿库保持原样（不删用户文件）。迁移失败按新库启动（等同一次首轮）。
    /// </summary>
    private void AdoptLegacyDb(string stablePath, string safe)
    {
        if (File.Exists(stablePath) || !Directory.Exists(_stateDir))
            return;
        try
        {
            var legacy = Directory.GetFiles(_stateDir, $"{safe}-*.db")
                .Where(p => !string.Equals(p, stablePath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (legacy is not null)
                File.Move(legacy, stablePath);
        }
        catch (Exception ex)
        {
            _log.Warn($"状态库迁移失败（{safe}）：{ex.Message}，将按新库启动");
        }
    }

    public void Dispose()
    {
        // 锁内摘除、锁外销毁（同 Reload）：Dispose 慢时不得卡住 Find/Tasks（v1.7.6）
        List<SyncTaskRunner> all;
        lock (_gate)
        {
            all = [.. _runners.Values];
            _runners.Clear();
        }
        foreach (var runner in all)
            runner.Dispose();
    }
}
