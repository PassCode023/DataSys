namespace DataSys.App;

/// <summary>
/// 单实例互斥门。TryAcquire 最多等待 timeout——旧实例退出清理（停任务/释放状态库）期间
/// 新实例不再被直接拒绝，而是等旧实例释放后立即接管（实测退出后 2~3 秒才能重启的问题根因）。
/// 上任持有者异常终止未释放（AbandonedMutexException）视为获得所有权。
/// </summary>
public sealed class SingleInstanceGate : IDisposable
{
    private readonly Mutex _mutex;
    private bool _owned;

    public SingleInstanceGate(string name)
    {
        _mutex = new Mutex(initiallyOwned: false, name);
    }

    public bool TryAcquire(TimeSpan timeout)
    {
        if (_owned) return true;
        try
        {
            _owned = _mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            _owned = true;   // 被放弃的互斥体归我们所有
        }
        return _owned;
    }

    public void Dispose()
    {
        if (_owned)
        {
            try { _mutex.ReleaseMutex(); } catch { /* 非所属线程等场景尽力而为 */ }
            _owned = false;
        }
        _mutex.Dispose();
    }
}
