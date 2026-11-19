using System.Security.Cryptography;

namespace DataSys.Core.Hashing;

/// <summary>SHA-256 文件哈希（hex 小写）。读取失败返回 null，绝不让哈希问题打断同步主流程。</summary>
public static class FileHasher
{
    /// <summary>测试接缝：注入替代哈希实现（如模拟网络盘慢读取）；null = 真实哈希。生产代码不得设置。</summary>
    internal static Func<string, string?>? HashOverride;

    public static string? HashFile(string path)
    {
        var injected = HashOverride;
        if (injected is not null)
            return injected(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return HashStream(stream);
        }
        catch
        {
            return null;
        }
    }

    public static string HashStream(Stream stream)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}
