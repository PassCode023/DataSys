namespace DataSys.Tests;

/// <summary>v2.0.0 S1-a：沙盒默认必须落在 %TEMP%，不得再依赖 D:\TestSrc / E:\TestDes；
/// 环境变量 DATASYS_TEST_ROOTS="本地根;远程根" 可指定根；Dispose 清理干净且不动用户提供的根。</summary>
[Collection("ui-serial")]
public class TestSandboxTests
{
    [Fact]
    public void 默认沙盒_落在TEMP且两端为不同目录_Dispose后删除()
    {
        var s = TestSandbox.Create();
        try
        {
            Assert.StartsWith(Path.GetTempPath(), s.LocalRoot, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetTempPath(), s.RemoteRoot, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(s.LocalRoot, s.RemoteRoot);
            Assert.True(Directory.Exists(s.LocalRoot) && Directory.Exists(s.RemoteRoot));
        }
        finally { s.Dispose(); }
        Assert.False(Directory.Exists(s.LocalRoot), "Dispose 后本地沙盒应已删除");
        Assert.False(Directory.Exists(s.RemoteRoot), "Dispose 后远程沙盒应已删除");
    }

    [Fact]
    public void 环境变量指定根_在根下建journey子目录_Dispose只删子目录()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"datasync-sandbox-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(baseDir, "L"));
        Directory.CreateDirectory(Path.Combine(baseDir, "R"));
        try
        {
            Environment.SetEnvironmentVariable("DATASYS_TEST_ROOTS", $"{baseDir}\\L;{baseDir}\\R");
            try
            {
                var s = TestSandbox.Create();
                try
                {
                    Assert.StartsWith($"{baseDir}\\L", s.LocalRoot, StringComparison.OrdinalIgnoreCase);
                    Assert.StartsWith($"{baseDir}\\R", s.RemoteRoot, StringComparison.OrdinalIgnoreCase);
                    Assert.True(Directory.Exists(s.LocalRoot));
                }
                finally { s.Dispose(); }
                Assert.False(Directory.Exists(s.LocalRoot), "只删自己建的子目录");
                Assert.True(Directory.Exists(Path.Combine(baseDir, "L")), "用户提供的根保留");
            }
            finally { Environment.SetEnvironmentVariable("DATASYS_TEST_ROOTS", null); }
        }
        finally { try { Directory.Delete(baseDir, recursive: true); } catch { } }
    }
}
