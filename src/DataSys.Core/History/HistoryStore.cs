using DataSys.Core.Logging;

namespace DataSys.Core.History;

/// <summary>
/// 历史版本库：被覆盖/删除的文件旧版集中存到本机
/// 「root/任务名/原相对路径/文件名.yyyyMMdd-HHmmss-mmm.ext」镜像结构。
/// 按「每文件最大份数 + 最大保留天数」双限自动清理；存档失败只记日志，绝不阻塞同步主流程。
/// </summary>
public sealed class HistoryStore
{
    private readonly string _taskDir;
    private readonly int _maxVersions;
    private readonly TimeSpan _retention;
    private readonly ISyncLogger _log;

    public HistoryStore(string root, string taskName, int maxVersions = 10,
        TimeSpan? retention = null, ISyncLogger? logger = null)
    {
        _taskDir = Path.Combine(root, Sanitize(taskName));
        _maxVersions = Math.Max(1, maxVersions);
        _retention = retention ?? TimeSpan.FromDays(90);
        _log = logger ?? new NullLog();
    }

    /// <summary>
    /// 把 sideRoot 下的 relPath 现存文件存档为历史版本。
    /// stampOverride 仅供测试注入归档时刻；返回是否实际存档。
    /// </summary>
    public bool Archive(string sideRoot, string relPath, DateTime? stampOverride = null)
    {
        try
        {
            var src = Path.Combine(sideRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(src))
                return false;

            var relDir = Path.GetDirectoryName(relPath.Replace('/', Path.DirectorySeparatorChar));
            var destDir = relDir is null ? _taskDir : Path.Combine(_taskDir, relDir);
            Directory.CreateDirectory(destDir);

            var name = Path.GetFileNameWithoutExtension(relPath);
            var ext = Path.GetExtension(relPath);
            var stamp = (stampOverride ?? DateTime.Now).ToString("yyyyMMdd-HHmmss-fff");
            var dest = Path.Combine(destDir, $"{name}.{stamp}{ext}");

            for (var i = 0; File.Exists(dest); i++)
                dest = Path.Combine(destDir, $"{name}.{stamp}-{i}{ext}");

            File.Copy(src, dest);
            // 副本时间戳记为归档时刻（File.Copy 会继承源文件时间，按天清理需要版本时间）
            File.SetLastWriteTimeUtc(dest, (stampOverride ?? DateTime.Now).ToUniversalTime());

            Prune(relPath);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"历史存档失败 {relPath}：{ex.Message}");
            return false;
        }
    }

    /// <summary>按「份数 + 天数」双限清理 relPath 的历史版本。</summary>
    private void Prune(string relPath)
    {
        try
        {
            var relDir = Path.GetDirectoryName(relPath.Replace('/', Path.DirectorySeparatorChar));
            var dir = relDir is null ? _taskDir : Path.Combine(_taskDir, relDir);
            if (!Directory.Exists(dir))
                return;

            var name = Path.GetFileNameWithoutExtension(relPath);
            var ext = Path.GetExtension(relPath);
            var mine = Directory.GetFiles(dir, $"{name}.*{ext}")
                .Where(f => LooksLikeVersion(Path.GetFileName(f), name, ext))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var cutoff = DateTime.Now - _retention;
            foreach (var f in mine.Where(f => File.GetLastWriteTimeUtc(f) < cutoff.ToUniversalTime()).ToList())
                File.Delete(f);
            mine = mine.Where(f => File.Exists(f)).ToList();

            for (var i = 0; i < mine.Count - _maxVersions; i++)
                File.Delete(mine[i]);
        }
        catch (Exception ex)
        {
            _log.Warn($"历史清理失败 {relPath}：{ex.Message}");
        }
    }

    private static bool LooksLikeVersion(string fileName, string name, string ext)
    {
        // name.yyyyMMdd-HHmmss-fff[-n]ext
        var stem = fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^ext.Length]
            : fileName;
        if (!stem.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase))
            return false;
        var stamp = stem[(name.Length + 1)..];
        return stamp.Length >= 18 && char.IsDigit(stamp[0]);
    }

    private static string Sanitize(string taskName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(taskName.Select(c => invalid.Contains(c) ? '_' : c));
    }

    private sealed class NullLog : ISyncLogger
    {
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message) { }
    }
}
