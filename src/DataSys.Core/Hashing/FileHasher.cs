using System.Security.Cryptography;

namespace DataSys.Core.Hashing;

/// <summary>SHA-256 文件哈希（hex 小写）。读取失败返回 null，绝不让哈希问题打断同步主流程。</summary>
public static class FileHasher
{
    /// <summary>测试接缝：注入替代哈希实现（如模拟网络盘慢读取）；null = 真实哈希。生产代码不得设置。</summary>
    internal static Func<string, string?>? HashOverride;

    public static string? HashFile(string path, CancellationToken cancel = default)
    {
        var injected = HashOverride;
        if (injected is not null)
        {
            // 注入实现与真实实现同一契约：读取失败返回 null，绝不打断同步主流程
            // （注入分支此前裸调用——测试并行下其他用例泄漏的接缝读到被占用/已删的文件时，
            // 异常会绕过下面的兜底直接炸掉整个通道，全量测试套件实测踩中）
            try
            {
                return injected(path);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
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
