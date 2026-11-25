using System.IO.Enumeration;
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
        onDirectory?.Invoke(root);

        // 单次枚举（FileSystemEnumerator）：大小/时间戳/属性随目录读取一次取得，
        // 不再逐条目二次 GetAttributes/FileInfo（旧实现每条目多 2~3 次系统调用，
        // 实机 21.8 万条目目录 370 秒 → 14 秒；扫描期间文件被删也不再抛异常中断整轮——
        // 元数据与目录项来自同一次目录读取，无「列出后再 stat 已消失」的竞态窗口）。
        // IgnoreInaccessible 必须保持 false：无权限子目录按错误处理（整轮失败、上层退避重试）。
        // 静默跳过会把不可读子树误判为「已删除」→ 对端跟着误删，绝不可以。
        using var e = new ScanEnumerator(root, filter, result, filtered, onScanned, onDirectory, cancel);
        while (e.MoveNext())
        {
        }

        // 完整性复核（v1.7.2）：枚举器对「要进入的子目录已经不存在」是静默跳过的（.NET 10 实测），
        // 而且根目录一旦打开，靠句柄往往还能读完——盘被拔、映射盘断线时扫描不会自己失败。
        // 带着残缺快照去比对，缺掉的子树会被当成这一端已删除并向对端传播，所以读完必须复核
        VerifyScanComplete(root, e.IntendedDirectories, e.ObservedDirectories);

        // 空壳目录清理（单次遍历，自深向浅）：统计每个目录的存活子项数（被收录条目的直接父目录计数），
        // 「无存活子项、但有被排除子项」的目录为空壳，整体丢弃；删除时向上递减父目录计数，
        // 嵌套空壳随之逐层塌缩。旧实现 ① 对每个目录做全表 StartsWith 扫描
        // （O(目录数×条目数)，20 万条目 22 秒、80 万条目 8 分钟）② 逐个判定时嵌套空壳的父目录
        // 会因「子壳还在」被误判为真目录（与遍历顺序相关的漏删）。
        var includedChildCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in result.Keys)
        {
            var parent = ParentOf(key);
            if (parent is null) continue;
            includedChildCount[parent] = includedChildCount.TryGetValue(parent, out var n) ? n + 1 : 1;
        }
        var filteredParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in filtered)
        {
            var parent = ParentOf(path);
            if (parent is not null)
                filteredParents.Add(parent);
        }
        foreach (var dirRel in result.Values.Where(e => e.IsDir).Select(e => e.RelPath)
                     .OrderByDescending(p => CountSlashes(p)))
        {
            var living = includedChildCount.TryGetValue(dirRel, out var n) ? n : 0;
            if (living == 0 && filteredParents.Contains(dirRel))
            {
                result.Remove(dirRel);
                var parent = ParentOf(dirRel);
                if (parent is not null)
                {
                    filteredParents.Add(parent);   // 被删的空壳视同「被排除后代」，父壳随之塌缩
                    if (includedChildCount.TryGetValue(parent, out var pn))
                        includedChildCount[parent] = pn - 1;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// 扫描完整性复核（v1.7.2）：读完之后根目录必须仍然可达，且每个打算进入的目录都确实读到过内容。
    /// 没读到内容的目录只可能是「真空目录」或「被静默跳过」——回头再看一眼磁盘：现在里面还有东西，
    /// 就说明扫描期间它读不出来，整轮按失败处理（上层退避重试），绝不出残缺快照。
    /// </summary>
    internal static void VerifyScanComplete(string root, IEnumerable<string> intendedDirectories,
        IReadOnlySet<string> observedDirectories)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"目录不存在或暂不可达：{root}");

        foreach (var dir in intendedDirectories)
        {
            if (observedDirectories.Contains(dir)) continue;
            bool hasChildren;
            try
            {
                hasChildren = Directory.EnumerateFileSystemEntries(dir).Any();
            }
            catch (DirectoryNotFoundException)
            {
                continue;   // 扫描期间被删除：它本来就不该出现在快照里
            }
            if (hasChildren)
                throw new IOException($"扫描结果不完整：目录在扫描期间无法读取：{dir}");
        }
    }

    /// <summary>
    /// 单次枚举器：在 ShouldIncludeEntry 里完成排除/重解析点判定（false = 不收录且不深入），
    /// 收录条目的元数据在 TransformEntry 一次成型。AttributesToSkip 必须为 0：
    /// 旧实现把隐藏/系统文件一并同步，这里保持同一口径。
    /// </summary>
    private sealed class ScanEnumerator : FileSystemEnumerator<FileEntry>
    {
        private readonly string _root;
        private readonly ExcludeMatcher _filter;
        private readonly Dictionary<string, FileEntry> _result;
        private readonly List<string> _filtered;
        private readonly Action<int>? _onScanned;
        private readonly Action<string>? _onDirectory;
        private readonly CancellationToken _cancel;
        private int _count;
        // 完整性复核用的两份清单：打算进入的目录 / 确实读到过内容的目录（见 VerifyScanComplete）
        private readonly HashSet<string> _intended = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _observed = new(StringComparer.OrdinalIgnoreCase);
        private string _lastObserved = "";

        internal IEnumerable<string> IntendedDirectories => _intended;
        internal IReadOnlySet<string> ObservedDirectories => _observed;

        public ScanEnumerator(string root, ExcludeMatcher filter,
            Dictionary<string, FileEntry> result, List<string> filtered,
            Action<int>? onScanned, Action<string>? onDirectory, CancellationToken cancel)
            : base(root, new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,   // 不可读子目录 → 整轮失败（详见 Scan 内注释）
                AttributesToSkip = 0,         // 隐藏/系统文件照常同步（与旧实现一致）
                MatchCasing = MatchCasing.PlatformDefault,
            })
        {
            _root = root;
            _filter = filter;
            _result = result;
            _filtered = filtered;
            _onScanned = onScanned;
            _onDirectory = onDirectory;
            _cancel = cancel;
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            _cancel.ThrowIfCancellationRequested();   // 大树扫描可中断（任务停止/重载时不再空转）
            // 同一目录的条目是连续上报的：只在目录变化时记一次，不为每个条目多分配一个字符串
            if (!_lastObserved.AsSpan().SequenceEqual(entry.Directory))
            {
                _lastObserved = entry.Directory.ToString();
                _observed.Add(_lastObserved);
            }
            var rel = Path.GetRelativePath(_root, entry.ToFullPath()).Replace('\\', '/');
            if (_filter.IsExcluded(rel)
                || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                _filtered.Add(rel);
                return false;
            }
            return true;
        }

        protected override FileEntry TransformEntry(ref FileSystemEntry entry)
        {
            var rel = Path.GetRelativePath(_root, entry.ToFullPath()).Replace('\\', '/');
            var e = entry.IsDirectory
                ? new FileEntry(rel, 0, entry.LastWriteTimeUtc.UtcDateTime, IsDir: true)
                : new FileEntry(rel, entry.Length, entry.LastWriteTimeUtc.UtcDateTime, IsDir: false);
            _result[rel] = e;
            _onScanned?.Invoke(++_count);
            return e;
        }

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            // 递归判定与收录判定相互独立：重解析点即使已被 ShouldIncludeEntry 排除，
            // 这里也必须拦下，否则 junction/symlink 仍会被深入枚举（实测 .NET 10 会穿透）
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            _intended.Add(entry.ToFullPath());
            _onDirectory?.Invoke(entry.ToFullPath());   // 与旧实现一致：进入目录前上报（扫描进度「正在扫描的目录」）
            return true;
        }
    }

    /// <summary>相对路径的直接父目录；顶层条目返回 null。</summary>
    private static string? ParentOf(string relPath)
    {
        var cut = relPath.LastIndexOf('/');
        return cut > 0 ? relPath[..cut] : null;
    }

    private static int CountSlashes(string relPath)
    {
        var n = 0;
        foreach (var c in relPath)
            if (c == '/') n++;
        return n;
    }
}
