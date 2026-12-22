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
    private Dictionary<string, List<string>>? _byDir;   // 父目录 → 直接子路径（v2.0.0 S3 范围查询用，与 _cache 同帧）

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
                {
                    var existed = _cache.ContainsKey(e.RelPath);   // v2.0.2：更新已有键不得再往目录索引追加重复子项
                    _cache[e.RelPath] = e;   // 字典为 OrdinalIgnoreCase，大小写变体同键覆盖
                    if (!existed) IndexAdd(e.RelPath);
                }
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
                {
                    if (_cache.Remove(p))
                        IndexRemove(p);
                }
            }
        }
    }

    /// <summary>范围查询（v2.0.0 S3）：从 scope 目录出发沿目录索引广度优先收集（O(范围内)）。</summary>
    public IReadOnlyCollection<string> GetBaselinePathsUnder(IReadOnlyCollection<string> dirs)
    {
        lock (_lock)
        {
            if (_cache is null)
                return _inner.GetBaselinePathsUnder(dirs);   // 缓存未建：底层库走默认遍历
            EnsureIndex();
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>(dirs);
            while (queue.Count > 0)
            {
                var dir = queue.Dequeue();
                if (!_byDir.TryGetValue(dir, out var children)) continue;
                foreach (var child in children)
                {
                    if (!result.Add(child)) continue;
                    if (_cache.TryGetValue(child, out var e) && e.IsDir)
                        queue.Enqueue(child);   // 目录：继续下钻收集嵌套内容
                }
            }
            return result;
        }
    }

    private void EnsureIndex()
    {
        if (_byDir is not null) return;
        _byDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _cache!.Keys)
            IndexAdd(p);
    }

    private void IndexAdd(string relPath)
    {
        if (_byDir is null) return;   // 索引未建：LoadBaseline 后 EnsureIndex 会整体重建
        var parent = ParentDirOf(relPath);
        if (!_byDir.TryGetValue(parent, out var list))
            _byDir[parent] = list = new List<string>();
        list.Add(relPath);
    }

    private void IndexRemove(string relPath)
    {
        if (_byDir is null) return;
        var parent = ParentDirOf(relPath);
        if (_byDir.TryGetValue(parent, out var list))
        {
            list.RemoveAll(p => string.Equals(p, relPath, StringComparison.OrdinalIgnoreCase));
            if (list.Count == 0) _byDir.Remove(parent);
        }
    }

    private static string ParentDirOf(string relPath)
    {
        var i = relPath.LastIndexOf('/');
        return i > 0 ? relPath[..i] : "";
    }

    public void Dispose()
    {
        if (_inner is IDisposable d)
            d.Dispose();
    }
}
