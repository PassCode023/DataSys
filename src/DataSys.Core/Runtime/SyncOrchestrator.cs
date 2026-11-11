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

    public SyncTaskRunner? Find(string name)
    {
        lock (_gate) return _runners.GetValueOrDefault(name);
    }

    public void StartAll()
    {
        List<SyncTaskConfig> configs;
        lock (_gate) configs = TaskConfigStore.Load(_configPath);

        foreach (var config in configs)
        {
            if (!config.Enabled) continue;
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

        // 停掉不再活跃的任务与需要重建的任务（配置内容变化也走重建，简单可靠）
        lock (_gate)
        {
            foreach (var runner in _runners.Values.ToList())
            {
                var latest = configs.FirstOrDefault(c => c.Name == runner.Name);
                if (latest is null || !latest.Enabled || latest != runner.Config)
                {
                    runner.Dispose();
                    _runners.Remove(runner.Name);
                }
            }
        }
        StartAll();
        _log.Info("编排器重载完成");
    }

    private SyncTaskRunner CreateRunner(SyncTaskConfig config)
    {
        // 任务名做文件名安全化 + 散列，避免重名/非法字符冲突
        var safe = string.Concat(config.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        var db = Path.Combine(_stateDir, $"{safe}-{config.Name.GetHashCode():X8}.db");
        var runner = new SyncTaskRunner(config, db, _log);
        runner.PassCompleted += (_, e) => PassCompleted?.Invoke(this, e);
        return runner;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var runner in _runners.Values)
                runner.Dispose();
            _runners.Clear();
        }
    }
}
