using System.IO.Enumeration;
using System.Runtime.ExceptionServices;
using DataSys.Core.Model;

namespace DataSys.Core.Scan;

/// <summary>
/// 递归扫描目录树，产出 相对路径 → 元数据快照。
/// 相对路径统一用 '/' 分隔；被排除规则命中的文件/目录（及其整个子树）不出现。
/// 跳过重解析点（junction/symlink），避免循环与意外穿透。
/// 子内容全被排除的目录（如 "build/*" 排除后只剩空壳）整体丢弃；真正的空目录保留（需参与同步）。
///
/// 单目录读错隔离（v1.7.5）：每个目录用自己的单层枚举器打开，读不出来的目录经 onUnreadable 上报后跳过，
/// 其余目录照常扫完——旧实现是单个递归枚举器，任何一个子目录读失败整轮作废，上层 5 秒后从头重扫，
/// 映射盘上只要有一个目录持续读不了，一个文件都同步不了（现场 v1.7.4：意外的网络错误）。
/// 读不出来的子树不进快照，由通道按「未知」保护（其下路径不拷不删、基线不动）——绝不能被当成「这一端已删除」。
/// </summary>
public static class TreeScanner
{
    /// <summary>连续读不出来的目录达到此数即判定盘整体失联（映射盘断线/被拔），整轮失败：
    /// 再扫下去只是逐目录干等超时。看「连续」不看「总数」：零散读不出来的目录再多，其余目录也要扫完。</summary>
    internal const int MaxConsecutiveUnreadable = 16;

    /// <summary>测试接缝：打开目录前调用，返回非 null = 这次打开失败（本机造不出网络错误 59 这类故障）。
    /// 生产代码不得设置。</summary>
    internal static Func<string, Exception?>? OpenFailureOverride;

    /// <summary>测试接缝：覆盖「根目录是否仍可读」的判定（本机造不出真实断线）。生产代码不得设置。</summary>
    internal static Func<string, bool>? RootReachableOverride;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool RootReachable(string root)
        => RootReachableOverride?.Invoke(root) ?? Directory.Exists(root);

    /// <param name="onUnreadable">读不出来的目录（相对路径 + 原因）；null = 不关心。</param>
    public static Dictionary<string, FileEntry> Scan(string root, ExcludeMatcher filter,
        Action<int>? onScanned = null, Action<string>? onDirectory = null,
        CancellationToken cancel = default, Action<string, Exception>? onUnreadable = null)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"目录不存在或暂不可达：{root}");
        return ScanCore(root, (root, ""), filter, onScanned, onDirectory, cancel, onUnreadable);
    }

    /// <summary>
    /// 扫描一个子树（v2.0.0 S3 增量重扫用）：absDir 为子树根（完整路径），relPrefix 为它相对任务根的
    /// 相对路径（空串 = 任务根本身，产出的键与全量扫描完全一致）。排除/重解析点/逐目录读错误隔离
    /// 与 <see cref="Scan"/> 同口径；子树根自己的目录条目也在产出里（relPrefix 非空时；v2.0.1），
    /// 并与其他目录条目一起过「空壳目录清理」——子内容全被排除的目录必须同样丢弃。
    /// 调用方保证目录存在。
    /// </summary>
    public static Dictionary<string, FileEntry> ScanSubtree(string absDir, string relPrefix, ExcludeMatcher filter,
        Action<int>? onScanned = null, CancellationToken cancel = default, Action<string, Exception>? onUnreadable = null)
    {
        if (!Directory.Exists(absDir))
            throw new DirectoryNotFoundException($"目录不存在或暂不可达：{absDir}");
        return ScanCore(absDir, (absDir, relPrefix), filter, onScanned, onDirectory: null, cancel, onUnreadable);
    }

    /// <summary>扫描核心（全量与子树共用）：从 start 开始深度优先逐目录读，产出 相对路径 → 元数据。
    /// fuseRoot 是「连续读不出来 → 复核根目录」的判定根：全量=任务根，子树=子树根。</summary>
    private static Dictionary<string, FileEntry> ScanCore(string fuseRoot, (string Full, string Rel) start,
        ExcludeMatcher filter, Action<int>? onScanned, Action<string>? onDirectory,
        CancellationToken cancel, Action<string, Exception>? onUnreadable)
    {
        var result = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        // 子树根自己的目录条目（v2.0.1）：全量里它来自父目录的枚举，重扫没有父目录视角——在这里补上，
        // 让它和其他目录条目一起过末尾的「空壳目录清理」。旧实现在调用方无条件补回：子内容全被排除的
        // 目录（如只剩 skip*.txt 的文件夹）全量会丢弃，增量却留着——下一轮比对把它当成对端多出来的目录
        if (start.Rel.Length > 0)
            result[start.Rel] = new FileEntry(start.Rel, 0, Directory.GetLastWriteTimeUtc(start.Full), IsDir: true);
        var filtered = new List<string>();   // 被排除/跳过的路径，用于判定「空壳目录」
        var state = new ScanState(filter, result, filtered, onScanned, cancel);
        // 待读目录（深度优先）：完整路径用来打开，相对路径用来产出快照键。每个目录独立打开，
        // 一个目录读不出来只影响它自己
        var pending = new Stack<(string Full, string Rel)>();
        pending.Push(start);
        var consecutiveUnreadable = 0;

        // 读不出来的目录：上报后跳过。连续达到阈值先复核根目录（v1.7.6）：深度优先下同一父目录里
        // 连续弹出的读不出来目录，多半是整片无权限（ACL 拒绝的子文件夹），不是盘失联——根还能读到
        // 就继续把其余目录扫完（重置计数，之后每再攒满一批复核一次）；根也读不到才是真断线，
        // 整轮按失败处理（交上层退避重试），否则剩下的每个目录都要干等一次超时
        void SkipUnreadable((string Full, string Rel) dir, Exception ex)
        {
            onUnreadable?.Invoke(dir.Rel, ex);
            if (++consecutiveUnreadable < MaxConsecutiveUnreadable)
                return;
            if (RootReachable(fuseRoot))
            {
                consecutiveUnreadable = 0;
                return;
            }
            throw new IOException(
                $"连续 {MaxConsecutiveUnreadable} 个目录无法读取且根目录不可达，疑似磁盘或网络盘已断开：{dir.Full}", ex);
        }

        while (pending.TryPop(out var dir))
        {
            cancel.ThrowIfCancellationRequested();
            onDirectory?.Invoke(dir.Full);   // 进入目录前上报（扫描进度「正在扫描的目录」）
            try
            {
                ReadDirectory(state, dir);
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                if (dir.Rel.Length == start.Rel.Length && dir.Rel == start.Rel) throw;   // 起点自己读不出来：整轮失败，上层退避重试
                // 「找不到路径」多半是目录在扫描期间被删除（用户/采集程序删的，下一轮自然清掉）——那不是读不出来。
                // 回头再看一眼磁盘：现在里面还有东西才算读不出来（带着复核给的原因）
                var unreadable = IsNotFound(ex) ? RecheckNotFound(dir.Full) : ex;
                if (unreadable is not null)
                {
                    SkipUnreadable(dir, unreadable);
                }
                continue;
            }
            consecutiveUnreadable = 0;
            foreach (var sub in state.Subdirectories)
                pending.Push(sub);
        }

        // 完整性复核（v1.7.2）：根目录一旦打开，靠句柄往往还能读完——盘被拔、映射盘断线时扫描不会自己失败。
        // 带着残缺快照去比对，缺掉的子树会被当成这一端已删除并向对端传播，所以读完必须复核
        if (!Directory.Exists(fuseRoot))
            throw new DirectoryNotFoundException($"目录不存在或暂不可达：{fuseRoot}");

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
    /// 读一个目录（不递归）：条目进快照，要深入的子目录经 <see cref="ScanState.Subdirectories"/> 交给调用方。
    /// </summary>
    private static void ReadDirectory(ScanState state, (string Full, string Rel) dir)
    {
        state.RelDirectory = dir.Rel;
        state.Subdirectories.Clear();
        if (OpenFailureOverride?.Invoke(dir.Full) is { } injected)
            ExceptionDispatchInfo.Capture(injected).Throw();   // 与真实打开失败走同一条路
        using var e = new DirectoryEnumerator(state, dir.Full);
        while (e.MoveNext())
        {
        }
    }

    /// <summary>枚举器报「找不到路径」的两种异常（.NET 10 实测：目录在扫描期间被删除 → DirectoryNotFoundException）。</summary>
    private static bool IsNotFound(Exception ex)
        => ex is DirectoryNotFoundException or FileNotFoundException;

    /// <summary>
    /// 「找不到路径」的复核（v1.7.2 完整性复核的逐目录版）：目录现在还在而且里面有东西，说明刚才其实是读不出来
    /// （映射盘偶发把「读不了」报成「找不到」）——返回对应异常；目录已消失/真空返回 null，不算错误。
    /// 不复核的话，读不出来的子树会被比对器当成「这一端已删除」并向对端传播。
    /// </summary>
    internal static Exception? RecheckNotFound(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).Any()
                ? new IOException($"扫描结果不完整：目录在扫描期间无法读取：{dir}")
                : null;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;   // 扫描期间被删除：它本来就不该出现在快照里
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            return ex;   // 复核自己也读不了（无权限等）：按读不出来上报，带上真实原因
        }
    }

    /// <summary>读目录可能出的错（文件系统/权限类）。其余异常（内存不足等）不属于「这个目录读不了」，照常向上抛。</summary>
    private static bool IsReadError(Exception ex)
        => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    /// <summary>一次扫描的共享状态：快照/排除清单/进度计数由各目录的单层枚举器共用。</summary>
    private sealed class ScanState(ExcludeMatcher filter, Dictionary<string, FileEntry> result,
        List<string> filtered, Action<int>? onScanned, CancellationToken cancel)
    {
        /// <summary>正在读的目录相对根的路径（根目录为空串）。</summary>
        public string RelDirectory = "";

        /// <summary>当前目录里要深入的子目录（完整路径 + 相对路径；每个目录读之前清空）。</summary>
        public readonly List<(string Full, string Rel)> Subdirectories = [];

        private int _count;
        public CancellationToken Cancel => cancel;
        public ExcludeMatcher Filter => filter;
        public Dictionary<string, FileEntry> Result => result;
        public List<string> Filtered => filtered;

        /// <summary>
        /// 条目的相对路径 = 所在目录的相对路径 + '/' + 条目名。不对每个条目调用 Path.GetRelativePath：
        /// 它内部对两端各做一次 GetFullPath，路径里带「~」（用户目录的 8.3 短名、名字含 ~ 的文件夹、
        /// Office 锁文件 ~$ 所在目录）时每次都会去磁盘尝试展开短名，基准实测每次 0.7~2 毫秒，
        /// 比直接拼接慢三个数量级。两种算法的结果一字不差（见测试）。
        /// </summary>
        public string RelOf(ReadOnlySpan<char> fileName)
            => RelDirectory.Length == 0
                ? fileName.ToString()
                : string.Concat(RelDirectory, "/", fileName);

        public void Counted() => onScanned?.Invoke(++_count);
    }

    /// <summary>
    /// 单层枚举器：在 ShouldIncludeEntry 里完成排除/重解析点判定（false = 不收录且不深入），
    /// 收录条目的元数据在 TransformEntry 一次成型。AttributesToSkip 必须为 0：
    /// 旧实现把隐藏/系统文件一并同步，这里保持同一口径。
    /// </summary>
    private sealed class DirectoryEnumerator : FileSystemEnumerator<FileEntry>
    {
        private readonly ScanState _state;
        private string _rel = "";   // 当前条目的相对路径：ShouldIncludeEntry 算一次，TransformEntry 复用

        public DirectoryEnumerator(ScanState state, string dir)
            : base(dir, new EnumerationOptions
            {
                IgnoreInaccessible = false,   // 不可读子目录 → 抛给 Scan 逐目录处理（记录为读不出来并跳过，子树按未知保护）
                AttributesToSkip = 0,         // 隐藏/系统文件照常同步（与旧实现一致）
                MatchCasing = MatchCasing.PlatformDefault,
            })
        {
            _state = state;
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            _state.Cancel.ThrowIfCancellationRequested();   // 大树扫描可中断（任务停止/重载时不再空转）
            var rel = _state.RelOf(entry.FileName);
            // 排除或重解析点：不收录也不深入——重解析点若深入会穿透 junction/symlink（实测 .NET 10 会穿透）；
            // 裸名字（不含 /）命中文件夹时整个子树一并排除（v1.7.4），用户「排除这个文件夹」的意图才落空不了
            if (_state.Filter.IsExcluded(rel) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                _state.Filtered.Add(rel);
                return false;
            }
            _rel = rel;
            if (entry.IsDirectory)
                _state.Subdirectories.Add((entry.ToFullPath(), rel));
            return true;
        }

        protected override FileEntry TransformEntry(ref FileSystemEntry entry)
        {
            var e = entry.IsDirectory
                ? new FileEntry(_rel, 0, entry.LastWriteTimeUtc.UtcDateTime, IsDir: true)
                : new FileEntry(_rel, entry.Length, entry.LastWriteTimeUtc.UtcDateTime, IsDir: false);
            _state.Result[_rel] = e;
            _state.Counted();
            return e;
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
