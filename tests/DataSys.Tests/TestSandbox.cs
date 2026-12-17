namespace DataSys.Tests;

/// <summary>
/// 旅程 E2E 的两端沙盒（v2.0.0 S1-a）：默认落在 %TEMP%\datasync-e2e-{guid}\Local|Remote，
/// 不再写死 D:\TestSrc / E:\TestDes——换机器、无 D:/E: 盘也能跑全套测试，
/// 也不会再往用户真实任务同步的目录里写测试文件夹。
/// 需要真实跨卷语义时设环境变量 DATASYS_TEST_ROOTS="本地根;远程根"（引擎的 File.Move
/// 跨卷自动退化为复制+删除，结果语义等价；默认同卷情形已覆盖全部旅程断言）。
/// </summary>
internal sealed class TestSandbox : IDisposable
{
    public string LocalRoot { get; }
    public string RemoteRoot { get; }
    private readonly string? _ownedRoot;            // %TEMP% 模式：整棵归我们，Dispose 全删
    private readonly List<string> _cleanup = new(); // env 模式：只删自己建的 journey 子目录

    private TestSandbox(string localRoot, string remoteRoot, string? ownedRoot)
    {
        LocalRoot = localRoot;
        RemoteRoot = remoteRoot;
        _ownedRoot = ownedRoot;
        if (ownedRoot is null) { _cleanup.Add(localRoot); _cleanup.Add(remoteRoot); }
        Directory.CreateDirectory(LocalRoot);
        Directory.CreateDirectory(RemoteRoot);
    }

    public static TestSandbox Create()
    {
        var env = Environment.GetEnvironmentVariable("DATASYS_TEST_ROOTS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            var parts = env.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
            {
                var label = ".datasync-journey-" + Guid.NewGuid().ToString("N");
                return new TestSandbox(Path.Combine(parts[0], label), Path.Combine(parts[1], label), ownedRoot: null);
            }
        }
        var root = Path.Combine(Path.GetTempPath(), $"datasync-e2e-{Guid.NewGuid():N}");
        return new TestSandbox(Path.Combine(root, "Local"), Path.Combine(root, "Remote"), ownedRoot: root);
    }

    public void Dispose()
    {
        try
        {
            if (_ownedRoot is not null) { Directory.Delete(_ownedRoot, recursive: true); return; }
            foreach (var dir in _cleanup)
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 清不掉的（泄漏 runner 占用等）留给 TestBootstrap 一小时后的清扫
        }
    }
}
