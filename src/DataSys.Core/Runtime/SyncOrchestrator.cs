using System.Collections.Concurrent;
using DataSys.Core.Config;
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

    public void StartAll()
    {
        List<SyncTaskConfig> configs;
        lock (_gate) configs = TaskConfigStore.Load(_configPath);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var config in configs)
        {
            if (!config.Enabled) continue;
            // 重名防线（v1.8.1）：字典键冲突的第二个任务此前被静默跳过（连日志都没有），
            // 用户看到「任务在列表里却永远不同步」。这里至少把事实写进日志；界面入口另有校验拦截。
            if (!seen.Add(config.Name))
            {
                _log.Warn($"配置里有重名任务「{config.Name}」，只启动第一个，其余同名任务已忽略（请检查 tasks.json）");
                continue;
            }
            lock (_gate)
            {
                if (_runners.ContainsKey(config.Name)) continue;
                var runner = CreateRunner(config);
                _runners[config.Name] = runner;
                runner.Start();
            }
        }
        _log.Info($"编排器启动：共 {configs.Count} 个任务，启用 {configs.Count(c => c.Enabled)} 个");
    }

    /// <summary>配置变更后调用：停掉已移除/禁用的任务，按最新配置重建其余任务。</summary>
    public void Reload()
    {
        List<SyncTaskConfig> configs;
        lock (_gate) configs = TaskConfigStore.Load(_configPath);
        var activeNames = configs.Where(c => c.Enabled).Select(c => c.Name).ToHashSet();

        // 停掉不再活跃的任务与需要重建的任务（配置内容变化也走重建，简单可靠）。
        // 锁内只摘除字典项（Find/Tasks 立即看不到它们），Dispose 放到锁外——
        // runner.Dispose 含最长 10 秒的通道 Join，在锁内做会让界面每秒的轮询跟着卡死（v1.7.6）
        List<SyncTaskRunner> toDispose;
        lock (_gate)
        {
            toDispose = [];
            foreach (var runner in _runners.Values.ToList())
            {
                var latest = configs.FirstOrDefault(c => c.Name == runner.Name);
                if (latest is null || !latest.Enabled || latest != runner.Config)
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

    private SyncTaskRunner CreateRunner(SyncTaskConfig config)
    {
        // 任务名做文件名安全化 + 稳定戳，避免重名/非法字符冲突；跨进程重启必须落在同一个文件上
        var safe = string.Concat(config.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        var db = Path.Combine(_stateDir, $"{safe}-{StableDbStamp(config.Name)}.db");
        AdoptLegacyDb(db, safe);
        var runner = RunnerFactoryOverride is { } factory ? factory(config, db) : new SyncTaskRunner(config, db, _log);
        runner.PassCompleted += (_, e) => PassCompleted?.Invoke(this, e);
        return runner;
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
