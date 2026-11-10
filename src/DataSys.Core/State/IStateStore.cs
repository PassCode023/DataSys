using DataSys.Core.Model;

namespace DataSys.Core.State;

/// <summary>基线状态库抽象：加载快照、成功动作记账、删除条目移除。</summary>
public interface IStateStore
{
    IReadOnlyDictionary<string, FileEntry> LoadBaseline();
    void Upsert(IEnumerable<FileEntry> entries);
    void Remove(IEnumerable<string> relPaths);
}
