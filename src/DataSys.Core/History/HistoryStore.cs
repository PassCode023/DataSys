using DataSys.Core.Logging;

namespace DataSys.Core.History;

/// <summary>
/// 历史版本库：被覆盖/删除的文件旧版集中存到本机
/// 「root/任务名/原相对路径/文件名.yyyyMMdd-HHmmss-mmm.ext」镜像结构。
/// 按「每文件最大份数 + 最大保留天数」双限自动清理。
/// v2.0.0 S2-a：存档失败不再被吞——返回 ArchiveOutcome，引擎据此阻断覆盖/删除动作
/// （安全网失效时继续覆盖等于无声丢失）；源不存在=没有要保护的旧版，不算失败。
/// </summary>
public sealed class HistoryStore
{
    /// <summary>一次存档的结果：Ok=可以继续覆盖/删除；Archived=是否实际存了档（源不存在=false）；
    /// Error=失败原因（仅 Ok=false 时有值）。</summary>
    public sealed record ArchiveOutcome(bool Ok, bool Archived, string? Error = null)
    {
        public static readonly ArchiveOutcome NothingToArchive = new(true, Archived: false);
        public static ArchiveOutcome Fail(string error) => new(false, Archived: false, error);
    }

    private readonly string _taskDir;
    private readonly int _maxVersions;
    private readonly TimeSpan _retention;
    private readonly long _maxTotalBytes;   // 0 = 不限（v2.0.0 S2-b）
    private readonly ISyncLogger _log;
    private readonly object _gate = new();   // v2.0.1：存档/清理/记账串行化——小文件并行复制（并发 4）会并发调用 Archive，
                                             // 不加锁时 _usageBytes 的加减会丢更新（总量上限悄悄失效）、两路清理会各删一遍
    private long _usageBytes;
    private bool _usageLoaded;
    private bool _capWarned;   // 总量超限且无可清理版本：只告警一次（回到上限内之后重新允许告警）

    public HistoryStore(string root, string taskName, int maxVersions = 10,
        TimeSpan? retention = null, long maxTotalBytes = 0, ISyncLogger? logger = null)
    {
        _taskDir = Path.Combine(root, HistoryDirName(taskName));
        _maxVersions = Math.Max(1, maxVersions);
        _retention = retention ?? TimeSpan.FromDays(90);
        _maxTotalBytes = Math.Max(0, maxTotalBytes);
        _log = logger ?? NullSyncLogger.Instance;
    }

    /// <summary>历史目录名（v1.9；v2.0.2 强化安全性）：普通任务名原样保留（既有用户的历史目录继续可见）；
    /// 危险名（"."/".."、保留设备名、非法文件名字符、结尾点/空格）追加任务名稳定哈希后缀——
    /// 旧实现只把非法字符换成 '_'，".." 会逃出历史根目录、"a:b" 与 "a?b" 会撞进同一个历史目录。</summary>
    internal static string HistoryDirName(string taskName)
    {
        if (IsSafeDirectoryName(taskName))
            return taskName;
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(taskName.Select(c => invalid.Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        if (safe.Length == 0) safe = "_";
        if (safe.Length > 64) safe = safe[..64];
        var stamp = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(taskName)))[..8];
        return $"{safe}-{stamp}";
    }

    private static bool IsSafeDirectoryName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or "..") return false;
        if (name.Length > 64) return false;   // 超长名截断 + 哈希，避免超过文件系统单段名上限
        if (name.EndsWith('.') || name.EndsWith(' ')) return false;
        var invalid = Path.GetInvalidFileNameChars();
        if (name.Any(c => invalid.Contains(c))) return false;
        // Windows 保留设备名（CON/NUL/COM1/LPT1 等，带扩展名同样保留）
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && stem[3] is >= '1' and <= '9')
            return false;
        return true;
    }

    /// <summary>
    /// 把 sideRoot 下的 relPath 现存文件存档为历史版本。
    /// stampOverride 仅供测试注入归档时刻。返回 ArchiveOutcome：Ok=false 时引擎必须放弃
    /// 后续的覆盖/删除（v2.0.0 S2-a 安全网阻断），按失败重试。
    /// </summary>
    public ArchiveOutcome Archive(string sideRoot, string relPath, DateTime? stampOverride = null)
    {
        lock (_gate)
        {
            try
            {
                EnsureUsageLoaded();   // 先装载存量口径（目录此刻还不含新文件），之后只增量记账
                var src = Path.Combine(sideRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(src))
                {
                    // File.Exists 把「读不到属性」也报成 false（与 SyncPass.StatPath 同一个坑）：那种文件
                    // 不能当成「没有要保护的旧版」放行删除——读不了现状就按失败阻断，稍后重试
                    var stat = StatSource(src);
                    if (stat is not null)
                        return ArchiveOutcome.Fail($"读不了源文件现状，无法确认旧版本是否安全：{stat.Message}");
                    return ArchiveOutcome.NothingToArchive;   // 源不存在=没有要保护的旧版，不算失败
                }

                var relDir = Path.GetDirectoryName(relPath.Replace('/', Path.DirectorySeparatorChar));
                var destDir = relDir is null ? _taskDir : Path.Combine(_taskDir, relDir);
                Directory.CreateDirectory(destDir);

                // 归档完成时刻只取一次：文件名里的时间戳与副本的修改时间是同一时刻（还原写回的时间戳、按天清理、
                // 界面显示三处口径一致）
                var now = stampOverride ?? DateTime.Now;
                var name = Path.GetFileNameWithoutExtension(relPath);
                var ext = Path.GetExtension(relPath);
                var stamp = now.ToString("yyyyMMdd-HHmmss-fff");
                var dest = Path.Combine(destDir, $"{name}.{stamp}{ext}");

                for (var i = 0; File.Exists(dest); i++)
                    dest = Path.Combine(destDir, $"{name}.{stamp}-{i}{ext}");

                File.Copy(src, dest);
                try
                {
                    // 副本时间戳记为归档时刻（File.Copy 会继承源文件时间，按天清理需要版本时间）。
                    // 只读源文件的副本若带 ReadOnly 属性（不同运行时/文件系统行为不一致），
                    // 下面的设时间戳会抛访问被拒绝——先清只读；失败时把半成品删掉，不留残档
                    MakeWritable(dest);
                    File.SetLastWriteTimeUtc(dest, now.ToUniversalTime());
                }
                catch
                {
                    try { MakeWritable(dest); File.Delete(dest); } catch { /* 清理尽力而为 */ }
                    throw;
                }

                AddUsage(new FileInfo(dest).Length);
                var freed = Prune(relPath);
                _usageBytes -= freed;
                return new ArchiveOutcome(true, Archived: true);
            }
            catch (Exception ex)
            {
                _log.Warn($"历史存档失败 {relPath}：{ex.Message}");
                return ArchiveOutcome.Fail(ex.Message);
            }
        }
    }

    /// <summary>File.Exists 报 false 时区分「确实不存在」与「读不了现状」：null = 不存在，非 null = 读不了的原因。</summary>
    private static Exception? StatSource(string src)
    {
        try
        {
            _ = new FileInfo(src).Length;
            return null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ex;
        }
    }

    /// <summary>归档文件是否位于本任务的历史目录里（v2.0.1 单版本还原入口的校验：
    /// 只接受本任务历史库里的归档，不把任意路径的内容写进同步目录）。</summary>
    internal bool Owns(string archivePath)
    {
        var taskDir = Path.GetFullPath(_taskDir);
        var full = Path.GetFullPath(archivePath);
        return full.Length > taskDir.Length
               && full.StartsWith(taskDir, StringComparison.OrdinalIgnoreCase)
               && full[taskDir.Length] == Path.DirectorySeparatorChar;
    }

    /// <summary>按「份数 + 天数 + 总量」三限清理 relPath 的历史版本，返回本次释放的字节数（供总量记账）。</summary>
    private long Prune(string relPath)
    {
        var freed = 0L;
        try
        {
            var relDir = Path.GetDirectoryName(relPath.Replace('/', Path.DirectorySeparatorChar));
            var dir = relDir is null ? _taskDir : Path.Combine(_taskDir, relDir);
            if (!Directory.Exists(dir))
                return 0;

            var name = Path.GetFileNameWithoutExtension(relPath);
            var ext = Path.GetExtension(relPath);
            // 只认「原文件名完全一致」的版本：旧判定只看「以 name. 开头、后面像时间戳」，把
            // report.20240101-120000-000.txt 的版本也算成 report.txt 的——report.txt 的份数清理
            // 会把它们当最旧的先删掉（带时间戳的文件名在采集/导出场景里很常见）
            var original = name + ext;
            var mine = Directory.GetFiles(dir, $"{name}.*{ext}")
                .Where(f => TrySplitVersionName(Path.GetFileName(f), out var mineName, out _)
                            && string.Equals(mineName, original, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var cutoff = DateTime.Now - _retention;
            foreach (var f in mine.Where(f => File.GetLastWriteTimeUtc(f) < cutoff.ToUniversalTime()).ToList())
            {
                var len = new FileInfo(f).Length;
                MakeWritable(f);
                File.Delete(f);
                freed += len;   // 删成功才记账：删失败时不能把还占着空间的版本算成已释放
            }
            mine = mine.Where(f => File.Exists(f)).ToList();

            for (var i = 0; i < mine.Count - _maxVersions; i++)
            {
                var len = new FileInfo(mine[i]).Length;
                MakeWritable(mine[i]);
                File.Delete(mine[i]);
                freed += len;
            }

            freed += PruneTotal();
        }
        catch (Exception ex)
        {
            _log.Warn($"历史清理失败 {relPath}：{ex.Message}");
        }
        return freed;
    }

    /// <summary>总量上限清理（v2.0.0 S2-b）：超限按归档时间从旧到新删，每个文件至少保留 1 份；
    /// 全部只剩一份仍超限就停手并记 Warn。返回释放的字节数。</summary>
    private long PruneTotal()
    {
        if (_maxTotalBytes <= 0) return 0;
        EnsureUsageLoaded();
        if (_usageBytes <= _maxTotalBytes) return 0;

        var freed = 0L;
        List<(string Path, long Bytes, DateTime TimeUtc)> files;
        try
        {
            files = Directory.EnumerateFiles(_taskDir, "*", SearchOption.AllDirectories)
                .Select(f => (Path: f, Bytes: new FileInfo(f).Length, TimeUtc: File.GetLastWriteTimeUtc(f)))
                .ToList();
        }
        catch (Exception ex)
        {
            _log.Warn($"历史总量清理无法枚举版本：{ex.Message}");
            return 0;
        }

        // 同一原文件的版本数（按 目录+原文件名 分组）：每组至少留 1 份
        var groupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            if (!TrySplitVersionName(Path.GetFileName(f.Path), out var original, out _)) continue;
            var key = VersionGroupKey(f.Path, original);
            groupCounts[key] = groupCounts.TryGetValue(key, out var n) ? n + 1 : 1;
        }

        foreach (var f in files.OrderBy(x => x.TimeUtc))
        {
            if (_usageBytes - freed <= _maxTotalBytes) break;
            if (!TrySplitVersionName(Path.GetFileName(f.Path), out var original, out _)) continue;
            var key = VersionGroupKey(f.Path, original);
            if (groupCounts.TryGetValue(key, out var count) && count <= 1)
                continue;   // 该文件只剩这一份：宁可超限也不删掉唯一旧版
            try
            {
                MakeWritable(f.Path);
                File.Delete(f.Path);
                groupCounts[key] = count - 1;
                freed += f.Bytes;
            }
            catch
            {
                // 删不掉（占用/权限）：跳过这份，继续试更旧的
            }
        }

        if (_usageBytes - freed > _maxTotalBytes)
        {
            if (!_capWarned)
            {
                _log.Warn($"历史总量已超上限 {_maxTotalBytes / 1024 / 1024} MB：各文件至少保留一份后已无可清理的版本");
                _capWarned = true;
            }
        }
        else
            _capWarned = false;   // 回到上限以内：下次再超时重新告警一次
        return freed;
    }

    private static string VersionGroupKey(string path, string originalName)
        => (Path.GetDirectoryName(path) ?? "") + "|" + originalName;

    private void AddUsage(long bytes) => _usageBytes += bytes;

    /// <summary>清掉 ReadOnly 属性（历史归档与同步目录里的只读文件都要能被清理/覆盖）。</summary>
    private static void MakeWritable(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    /// <summary>测试诊断：当前的已用字节合计（应始终等于历史目录里现有文件的大小之和）。</summary>
    internal long UsageBytesForTest
    {
        get
        {
            lock (_gate)
            {
                EnsureUsageLoaded();
                return _usageBytes;
            }
        }
    }

    /// <summary>首次使用时对历史目录求和一次，之后增删记账（大目录只全量算一次）。</summary>
    private void EnsureUsageLoaded()
    {
        if (_usageLoaded) return;
        try
        {
            _usageBytes = Directory.Exists(_taskDir)
                ? Directory.EnumerateFiles(_taskDir, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length)
                : 0;
            _usageLoaded = true;
        }
        catch (Exception ex)
        {
            _log.Warn($"历史总量统计失败（本轮跳过总量清理）：{ex.Message}");
        }
    }

    // ---------- 历史版本浏览（v1.9 历史版本窗体用） ----------

    /// <summary>一条历史版本：归档文件、原相对路径、归档时刻（本机时间）、大小。</summary>
    public sealed record HistoryVersion(string ArchivePath, string RelPath, DateTime ArchivedAt, long Bytes);

    /// <summary>枚举该任务名下全部历史版本（时间新在前）。文件名不符合版本命名的跳过。</summary>
    public IReadOnlyList<HistoryVersion> ListAll()
    {
        var list = new List<HistoryVersion>();
        if (!Directory.Exists(_taskDir))
            return list;
        foreach (var file in Directory.EnumerateFiles(_taskDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(_taskDir, file);
            if (!TrySplitVersionName(Path.GetFileName(rel), out var originalName, out var archivedAt))
                continue;
            // 根级文件 GetDirectoryName 返回空串（不是 null）——拼斜杠会产出「/doc.txt」这种
            // 根转义路径，还原时 Path.Combine 会直接逃出任务根（回归测试实锤后修正）
            var relDir = Path.GetDirectoryName(rel);
            var relPath = string.IsNullOrEmpty(relDir) ? originalName : relDir.Replace('\\', '/') + "/" + originalName;
            list.Add(new HistoryVersion(file, relPath, archivedAt, new FileInfo(file).Length));
        }
        return list.OrderByDescending(v => v.ArchivedAt).ThenBy(v => v.RelPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly System.Text.RegularExpressions.Regex VersionNameRegex = new(
        @"^(?<name>.+)\.(?<stamp>\d{8}-\d{6}-\d{3})(?:-\d+)?(?<ext>\..+)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// 「还原文件夹到时间点 T」的版本选取（v2.0.0 S2-c）：范围内每个有历史的文件，
    /// 取「归档时间晚于 T 的最早一份」——归档保存的是被替换前一刻的内容，晚于 T 的最早归档
    /// 就是 T 时刻的内容。没有晚于 T 的归档的文件不出现在结果里（当前内容即 T 时刻的内容，保持不动）。
    /// folderRel 为空串 = 整个任务。
    /// </summary>
    public IReadOnlyList<HistoryVersion> VersionsAsOf(string folderRel, DateTime asOf)
    {
        var prefix = folderRel.Length == 0 ? "" : folderRel.TrimEnd('/') + "/";
        return ListAll()
            .Where(v => v.ArchivedAt > asOf)
            .Where(v => prefix.Length == 0 || v.RelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .GroupBy(v => v.RelPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(v => v.ArchivedAt).First())
            .OrderBy(v => v.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>拆解版本文件名「name.yyyyMMdd-HHmmss-fff[-n].ext」→（原文件名 name.ext，归档时刻）。
    /// 「-n」是并发改名保护的序号后缀；无扩展名（ext 段缺失）同样支持；非版本命名的文件返回 false。
    /// 不用 Path.GetExtension：无扩展名文件的时间戳段会被它整个当成扩展名。</summary>
    internal static bool TrySplitVersionName(string fileName, out string originalName, out DateTime archivedAt)
    {
        originalName = "";
        archivedAt = default;
        var match = VersionNameRegex.Match(fileName);
        if (!match.Success)
            return false;
        if (!DateTime.TryParseExact(match.Groups["stamp"].Value, "yyyyMMdd-HHmmss-fff",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var stamp))
            return false;
        originalName = match.Groups["name"].Value + match.Groups["ext"].Value;
        archivedAt = stamp;
        return true;
    }

}
