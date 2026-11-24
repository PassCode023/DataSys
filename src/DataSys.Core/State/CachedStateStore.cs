using DataSys.Core.Model;

namespace DataSys.Core.State;

/// <summary>
/// 基线常驻内存缓存层：首次 LoadBaseline 从底层库读出后驻留，此后每轮通道不再全量读库
/// （60 万行每次 0.7~0.8 秒 + 104MB 分配，30 秒轮询任务持续付费）。Upsert/Remove 写穿落库
/// 并同帧更新缓存，落库时机/事务语义与直连完全一致；返回的字典与缓存是同一实例——
/// 调用方（SyncPass 清理基线）对它的删改必须走 Remove，否则缓存脱钩。
/// </summary>
public sealed class CachedStateStore : IStateStore, IDisposable
{
    private readonly IStateStore _inner;
    private readonly object _lock = new();
    private Dictionary<string, FileEntry>? _cache;

    public CachedStateStore(IStateStore inner) => _inner = inner;

    public Dictionary<string, FileEntry> LoadBaseline()
    {
        lock (_lock)
        {
            if (_cache is null)
                _cache = _inner.LoadBaseline();
            return _cache;
        }
    }

    public void Upsert(IEnumerable<FileEntry> entries)
    {
        lock (_lock)
        {
            _inner.Upsert(entries);
            if (_cache is not null)
            {
                foreach (var e in entries)
                    _cache[e.RelPath] = e;   // 字典为 OrdinalIgnoreCase，大小写变体同键覆盖
            }
        }
    }

    public void Remove(IEnumerable<string> relPaths)
    {
        lock (_lock)
        {
            _inner.Remove(relPaths);
            if (_cache is not null)
            {
                foreach (var p in relPaths)
                    _cache.Remove(p);
            }
        }
    }

    public void Dispose()
    {
        if (_inner is IDisposable d)
            d.Dispose();
    }
}
