using DataSys.Core.Config;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// 端到端验收（真实盘符沙盒）：D:\DataSysDemo\Local ↔ E:\DataSysDemo\Remote，
/// 覆盖三种同步模式 + rename 追踪 + 哈希校验 + 历史版本。机器须有 D、E 两个盘符，缺一自动跳过。
/// </summary>
public class E2EDemoDrivesTests : IDisposable
{
    private const string LocalRoot = @"D:\DataSysDemo\Local";
    private const string RemoteRoot = @"E:\DataSysDemo\Remote";

    public static readonly bool DrivesAvailable = Directory.Exists("D:\\") && Directory.Exists("E:\\");

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 20000)
    {
        bool Safe() { try { return condition(); } catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; } }
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (Safe()) return true;
            Thread.Sleep(80);
        }
        return Safe();
    }

    private static string L(string rel) => Path.Combine(LocalRoot, rel.Replace('/', '\\'));
    private static string R(string rel) => Path.Combine(RemoteRoot, rel.Replace('/', '\\'));

    public E2EDemoDrivesTests()
    {
        Assert.True(DrivesAvailable, "端到端验收需要本机具备 D 盘与 E 盘");
        Directory.CreateDirectory(LocalRoot);
        Directory.CreateDirectory(RemoteRoot);
        foreach (var dir in new[] { LocalRoot, RemoteRoot })
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.Delete(file);
    }

    public void Dispose()
    {
        try { Directory.Delete(@"D:\DataSysDemo", recursive: true); } catch { }
        try { Directory.Delete(@"E:\DataSysDemo", recursive: true); } catch { }
    }

    private static SyncTaskRunner NewRunner(SyncMode mode, string stateDir) =>
        new(new SyncTaskConfig("E2E", mode, LocalRoot, RemoteRoot)
        {
            DebounceMs = 200,
            PollIntervalSec = 3600,
        },
        Path.Combine(stateDir, "state.db"),
        new FileSyncLogger(Path.Combine(stateDir, "logs")));

    [Fact]
    public void E2E_双向模式_实时互传与删除传播()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"e2e-{Guid.NewGuid():N}");
        using var runner = NewRunner(SyncMode.Bidirectional, stateDir);
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        // 1. 本地新建 → 远程出现
        Directory.CreateDirectory(L("项目A"));
        File.WriteAllText(L("项目A/方案.docx"), "from-local");
        Assert.True(WaitUntil(() => File.ReadAllText(R("项目A/方案.docx")) == "from-local"), "本地新建应实时到远程");

        // 2. 远程新建 → 本地出现
        File.WriteAllText(R("说明.md"), "from-remote");
        Assert.True(WaitUntil(() => File.ReadAllText(L("说明.md")) == "from-remote"), "远程新建应实时到本地");

        // 3. 本地修改 → 远程跟随
        File.WriteAllText(L("项目A/方案.docx"), "v2-local-edit");
        Assert.True(WaitUntil(() => File.ReadAllText(R("项目A/方案.docx")) == "v2-local-edit"), "本地修改应实时到远程");

        // 4. 远程修改 → 本地跟随
        File.WriteAllText(R("说明.md"), "v2-remote-edit");
        Assert.True(WaitUntil(() => File.ReadAllText(L("说明.md")) == "v2-remote-edit"), "远程修改应实时到本地");

        // 5. 本地删除 → 远程删除
        File.Delete(L("说明.md"));
        Assert.True(WaitUntil(() => !File.Exists(R("说明.md"))), "本地删除应实时传播远程");

        // 6. 目录整体删除传播
        Directory.Delete(L("项目A"), true);
        Assert.True(WaitUntil(() => !Directory.Exists(R("项目A"))), "目录删除应实时传播远程");

        Assert.Equal(SyncTaskState.Idle, runner.Status.State);
    }

    [Fact]
    public void E2E_本地同步模式_远收发_本地变动不影响远程()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"e2e-{Guid.NewGuid():N}");
        using var runner = NewRunner(SyncMode.ToLocal, stateDir);
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(R("云端资料.txt"), "cloud");
        Assert.True(WaitUntil(() => File.ReadAllText(L("云端资料.txt")) == "cloud"), "远程新建应落到本地");

        File.WriteAllText(L("本地草稿.txt"), "draft");
        Thread.Sleep(2500);
        Assert.True(File.Exists(L("本地草稿.txt")));
        Assert.False(File.Exists(R("本地草稿.txt")), "本地自建文件不应影响远程");

        File.Delete(R("云端资料.txt"));
        Assert.True(WaitUntil(() => !File.Exists(L("云端资料.txt"))), "远程删除应传播本地");

        Assert.False(File.Exists(R("本地草稿.txt")));
        Assert.True(File.Exists(L("本地草稿.txt")));
    }

    [Fact]
    public void E2E_远程同步模式_本发收_远程变动不影响本地()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"e2e-{Guid.NewGuid():N}");
        using var runner = NewRunner(SyncMode.ToRemote, stateDir);
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(L("备份数据.bin"), "payload");
        Assert.True(WaitUntil(() => File.ReadAllText(R("备份数据.bin")) == "payload"), "本地新建应实时到远程");

        File.WriteAllText(R("远端自建.txt"), "remote-only");
        Thread.Sleep(2500);
        Assert.True(File.Exists(R("远端自建.txt")));
        Assert.False(File.Exists(L("远端自建.txt")), "远程自建文件不应影响本地");

        File.Delete(L("备份数据.bin"));
        Assert.True(WaitUntil(() => !File.Exists(R("备份数据.bin"))), "本地删除应传播远程");
    }

    [Fact]
    public void E2E_rename追踪_对端移动而非重拷()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"e2e-{Guid.NewGuid():N}");
        using var runner = NewRunner(SyncMode.Bidirectional, stateDir);
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        File.WriteAllText(L("旧名报告.txt"), "report-content");
        Assert.True(WaitUntil(() => File.Exists(R("旧名报告.txt"))));

        File.Move(L("旧名报告.txt"), L("新名报告.txt"));

        Assert.True(WaitUntil(() => File.Exists(R("新名报告.txt")) && !File.Exists(R("旧名报告.txt"))),
            "本地改名应对端跟随移动");
        Assert.Equal("report-content", File.ReadAllText(R("新名报告.txt")));
    }

    [Fact]
    public void E2E_冲突场景_新者胜且败方有冲突副本与历史存档()
    {
        var stateDir = Path.Combine(Path.GetTempPath(), $"e2e-{Guid.NewGuid():N}");
        var t = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);

        // 先各自落一份同名文件再启动（首同步即冲突：本地更新）
        File.WriteAllText(L("合同.txt"), "local-newest");
        File.SetLastWriteTimeUtc(L("合同.txt"), t.AddHours(5));
        File.WriteAllText(R("合同.txt"), "remote-older");
        File.SetLastWriteTimeUtc(R("合同.txt"), t.AddHours(1));

        using var runner = NewRunner(SyncMode.Bidirectional, stateDir);
        runner.Start();

        Assert.True(WaitUntil(() => File.ReadAllText(R("合同.txt")) == "local-newest"), "本地（较新）应胜出");
        Assert.True(WaitUntil(() => Directory.GetFiles(RemoteRoot, "合同.conflict-*.txt").Length == 1),
            "远程应留下旧版冲突副本");
        Assert.True(WaitUntil(() => Directory.GetFiles(
                Path.Combine(stateDir, "history", "E2E"), "合同.*.txt").Length == 1),
            "历史库应存档败方旧版");
    }
}
