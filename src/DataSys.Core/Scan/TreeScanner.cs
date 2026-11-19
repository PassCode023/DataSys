using DataSys.Core.Model;

namespace DataSys.Core.Scan;

/// <summary>
/// 递归扫描目录树，产出 相对路径 → 元数据快照。
/// 相对路径统一用 '/' 分隔；被排除规则命中的文件/目录（及其整个子树）不出现。
/// 跳过重解析点（junction/symlink），避免循环与意外穿透。
/// 子内容全被排除的目录（如 "build/*" 排除后只剩空壳）整体丢弃；真正的空目录保留（需参与同步）。
/// </summary>
public static class TreeScanner
{
    public static Dictionary<string, FileEntry> Scan(string root, ExcludeMatcher filter,
        Action<int>? onScanned = null, Action<string>? onDirectory = null,
        CancellationToken cancel = default)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"目录不存在或暂不可达：{root}");

        var result = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var filtered = new List<string>();   // 被排除/跳过的路径，用于判定「空壳目录」
        var stack = new Stack<string>();
        var count = 0;
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            onDirectory?.Invoke(dir);
            foreach (var full in Directory.EnumerateFileSystemEntries(dir))
            {
                cancel.ThrowIfCancellationRequested();   // 大树扫描可中断（任务停止/重载时不再空转）
                var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                var attr = File.GetAttributes(full);
                if (filter.IsExcluded(rel) || attr.HasFlag(FileAttributes.ReparsePoint))
                {
                    filtered.Add(rel);
                    continue;
                }

                if (attr.HasFlag(FileAttributes.Directory))
                {
                    result[rel] = new FileEntry(rel, 0, Directory.GetLastWriteTimeUtc(full), IsDir: true);
                    stack.Push(full);
                }
                else
                {
                    var info = new FileInfo(full);
                    result[rel] = new FileEntry(rel, info.Length, info.LastWriteTimeUtc, IsDir: false);
                }
                onScanned?.Invoke(++count);
            }
        }

        foreach (var dirRel in result.Values.Where(e => e.IsDir).Select(e => e.RelPath).ToList())
        {
            var prefix = dirRel + "/";
            var hasIncludedChild = result.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            var hadFilteredChild = filtered.Any(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (!hasIncludedChild && hadFilteredChild)
                result.Remove(dirRel);
        }
        return result;
    }
}
