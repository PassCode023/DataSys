using System.Collections.Concurrent;
using DataSys.Core.Model;
using Microsoft.Data.Sqlite;

namespace DataSys.Core.State;

/// <summary>
/// 基线状态库：记录上次同步成功时每条相对路径的 size + mtimeUtc + isDir。
/// 路径键统一小写存储（Windows 文件系统大小写不敏感）。
/// </summary>
public sealed class SqliteStateStore : IStateStore, IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly object _lock = new();

    public SqliteStateStore(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS baseline (
                relpath TEXT PRIMARY KEY,
                size    INTEGER NOT NULL,
                mtime   INTEGER NOT NULL,
                isdir   INTEGER NOT NULL,
                hash    TEXT NULL
            )
            """;
        cmd.ExecuteNonQuery();
        // 旧版库补列（新库已含）
        try
        {
            cmd.CommandText = "ALTER TABLE baseline ADD COLUMN hash TEXT NULL";
            cmd.ExecuteNonQuery();
        }
        catch (SqliteException) { /* 列已存在 */ }
    }

    /// <summary>加载整份基线快照（键为原始大小写，按 OrdinalIgnoreCase 比较）。</summary>
    public Dictionary<string, FileEntry> LoadBaseline()
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT relpath, size, mtime, isdir, hash FROM baseline";
            using var reader = cmd.ExecuteReader();
            var dict = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                var relPath = reader.GetString(0);
                dict[relPath] = new FileEntry(
                    relPath,
                    reader.GetInt64(1),
                    new DateTime(reader.GetInt64(2), DateTimeKind.Utc),
                    reader.GetInt32(3) != 0,
                    reader.IsDBNull(4) ? null : reader.GetString(4));
            }
            return dict;
        }
    }

    /// <summary>成功执行动作后写入/覆盖条目。</summary>
    public void Upsert(IEnumerable<FileEntry> entries)
    {
        lock (_lock)
        {
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO baseline(relpath, size, mtime, isdir, hash) VALUES($p, $s, $m, $d, $h)
                ON CONFLICT(relpath) DO UPDATE SET size=$s, mtime=$m, isdir=$d, hash=$h
                """;
            var p = cmd.Parameters.AddWithValue("$p", "");
            var s = cmd.Parameters.AddWithValue("$s", 0L);
            var m = cmd.Parameters.AddWithValue("$m", 0L);
            var d = cmd.Parameters.AddWithValue("$d", 0);
            var h = cmd.Parameters.AddWithValue("$h", DBNull.Value);
            foreach (var e in entries)
            {
                p.Value = e.RelPath.ToLowerInvariant();
                s.Value = e.Size;
                m.Value = e.MtimeUtc.Ticks;
                d.Value = e.IsDir ? 1 : 0;
                h.Value = (object?)e.Hash ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>成功删除后移除条目。</summary>
    public void Remove(IEnumerable<string> relPaths)
    {
        lock (_lock)
        {
            using var tx = _conn.BeginTransaction();
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM baseline WHERE relpath=$p";
            var p = cmd.Parameters.AddWithValue("$p", "");
            foreach (var path in relPaths)
            {
                p.Value = path.ToLowerInvariant();
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void Dispose()
    {
        _conn.Dispose();
        // 连接池默认保留打开的文件句柄：不清池的话库文件在 Dispose 后仍被锁住
        // （旧库迁移的 File.Move、测试清理的 File.Delete 都会静默失败）
        SqliteConnection.ClearPool(_conn);
    }
}
