using DataSys.Core.Model;

namespace DataSys.Core.Scan;

/// <summary>
/// 递归扫描目录树，产出 相对路径 → 元数据快照。
/// 相对路径统一用 '/' 分隔；被排除规则命中的文件/目录（及其整个子树）不出现。
/// 跳过重解析点（junction/symlink），避免循环与意外穿透。
/// </summary>
public static class TreeScanner
{
    public static Dictionary<string, FileEntry> Scan(string root, ExcludeMatcher filter)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"目录不存在或暂不可达：{root}");

        var result = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var full in Directory.EnumerateFileSystemEntries(dir))
            {
                var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (filter.IsExcluded(rel))
                    continue;

                var attr = File.GetAttributes(full);
                if (attr.HasFlag(FileAttributes.ReparsePoint))
                    continue;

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
            }
        }

        // 内容全被排除的目录（如 "build/*" 排除后只剩空壳）整体丢弃，由内向外逐层判定
        foreach (var dirRel in result.Values.Where(e => e.IsDir)
                                            .Select(e => e.RelPath)
                                            .OrderByDescending(p => p.Count(c => c == '/'))
                                            .ToList())
        {
            var prefix = dirRel + "/";
            if (!result.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                result.Remove(dirRel);
        }
        return result;
    }
}
