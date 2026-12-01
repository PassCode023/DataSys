namespace DataSys.Tests;

/// <summary>
/// 测试夹具：用真实 ACL 拒绝当前用户列目录（文件属主自己就能设，不需要管理员），
/// 造出「扫描时读不出来的目录」。Dispose 还原权限——不还原的话临时目录删不掉。
/// </summary>
internal static class AclDeny
{
    /// <summary>当前用户的 Windows 账号（icacls 要「域\用户」完整形式；Git Bash 的 whoami 只给用户名）。</summary>
    private static string CurrentAccount => $"{Environment.UserDomainName}\\{Environment.UserName}";

    /// <summary>让 <paramref name="dir"/> 及其现有子项对当前用户不可读；返回值 Dispose 时还原。</summary>
    public static IDisposable List(string dir)
    {
        Run(dir, $"/deny \"{CurrentAccount}:(OI)(CI)F\"");
        return new Restore(() => Run(dir, $"/remove:d \"{CurrentAccount}\""));
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose()
        {
            try { undo(); }
            catch { /* 还原失败只影响临时目录清理，不掩盖测试结果 */ }
        }
    }

    private static void Run(string dir, string arguments)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls.exe", $"\"{dir}\" {arguments}")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        p.WaitForExit(10_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"icacls {arguments} 失败（退出码 {p.ExitCode}）");
    }
}
