using DataSys.Core.Model;

namespace DataSys.Core.State;

/// <summary>基线状态库抽象：加载快照、成功动作记账、删除条目移除。</summary>
public interface IStateStore
{
    Dictionary<string, FileEntry> LoadBaseline();
    void Upsert(IEnumerable<FileEntry> entries);
    void Remove(IEnumerable<string> relPaths);

    /// <summary>位于任一给定目录（含嵌套子目录）之下的基线路径（v2.0.0 S3 增量比对的范围查询）。
    /// 默认遍历全量基线（O(N)，正确性同口径）；CachedStateStore 用目录索引做 O(范围内) 实现。</summary>
    IReadOnlyCollection<string> GetBaselinePathsUnder(IReadOnlyCollection<string> dirs)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in LoadBaseline().Keys)
            if (UnderAnyDir(p, dirs))
                result.Add(p);
        return result;
    }

    /// <summary>路径是否位于任一给定目录之下（祖先链上任一目录命中即算；"" 代表根 → 全部命中）。</summary>
    internal static bool UnderAnyDir(string relPath, IReadOnlyCollection<string> dirs)
    {
        foreach (var d in dirs)
        {
            if (d.Length == 0) return true;   // 根：全部都在范围内
            if (relPath.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
