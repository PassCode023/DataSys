using System.Security.Cryptography;

namespace DataSys.Core.Hashing;

/// <summary>SHA-256 文件哈希（hex 小写）。读取失败返回 null，绝不让哈希问题打断同步主流程。
/// 测试注入走 SyncPassOptions.HashFile（v2.0.0 S1-b）——进程级静态接缝已删除，无跨测试污染。</summary>
public static class FileHasher
{
    public static string? HashFile(string path, CancellationToken cancel = default)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return HashStream(stream, cancel);
        }
        catch (OperationCanceledException)
        {
            throw;   // 取消必须向上传播：大文件哈希中途可被打断（v1.7.4），不得被兜底 catch 吞掉
        }
        catch
        {
            return null;
        }
    }

    /// <summary>逐块计算（1MB），每块检查取消令牌——大文件哈希中途可被打断（v1.7.4）。</summary>
    public static string HashStream(Stream stream, CancellationToken cancel = default)
    {
        using var sha = SHA256.Create();
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, read, buffer, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }
}
