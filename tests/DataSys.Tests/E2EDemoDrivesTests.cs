using DataSys.Core.Config;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>
/// 端到端验收（%TEMP% 沙盒）：本地 ↔ 远程两个目录跑真实引擎 + 真实 FileSystemWatcher，
/// 覆盖三种同步模式 + rename 追踪 + 哈希校验 + 历史版本 + 目录删除保护（v1.8.1）。
/// v1.8.1 起不再使用固定真实盘根目录（旧 D:\DataSysDemo / E:\DataSysDemo 会清空那里的一切
/// 现存文件、Dispose 还整树删除，且无 D/E 盘的机器直接失败）——全部落 %TEMP% 测试沙盒，
/// 随 Dispose 清理（旧实现每跑一次在 %TEMP% 漏 5 个 e2e-* 目录从不清理）。
/// </summary>
public class E2EDemoDrivesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-e2e-{Guid.NewGuid():N}");
    private string LocalRoot => Path.Combine(_root, "Local");
    private string RemoteRoot => Path.Combine(_root, "Remote");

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

    private string L(string rel) => Path.Combine(LocalRoot, rel.Replace('/', '\\'));
    private string R(string rel) => Path.Combine(RemoteRoot, rel.Replace('/', '\\'));

    public E2EDemoDrivesTests()
    {
        Directory.CreateDirectory(LocalRoot);
        Directory.CreateDirectory(RemoteRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SyncTaskRunner NewRunner(SyncMode mode, string stateTag) =>
        new(new SyncTaskConfig("E2E", mode, LocalRoot, RemoteRoot)
        {
            DebounceMs = 200,
            PollIntervalSec = 3600,
        },
        Path.Combine(_root, stateTag, "state.db"),
        new FileSyncLogger(Path.Combine(_root, stateTag, "logs")));

    [Fact]
    public void E2E_双向模式_实时互传与删除传播()
    {
        using var runner = NewRunner(SyncMode.Bidirectional, "state-bidirectional");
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

        // 落盘先于通道收尾（CompletePass 尚在发布状态）：CI 慢机上立即断言会撞到 Syncing，
        // 等状态回到空闲再断言（v2.0.2 CI 稳定性）
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle), "目录删除传播后应回到空闲");
        Assert.Equal(SyncTaskState.Idle, runner.Status.State);
    }

    [Fact]
    public void E2E_本地同步模式_远收发_本地变动不影响远程()
    {
        using var runner = NewRunner(SyncMode.ToLocal, "state-tolocal");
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
        using var runner = NewRunner(SyncMode.ToRemote, "state-toremote");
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

    /// <summary>v1.8.1（P0）：源端删除整个文件夹时，目标端该文件夹内的自建文件必须保留——
    /// 旧实现 Directory.Delete(recursive) 把它连带删除且不进历史库（评估探针实锤后整改）。</summary>
    [Fact]
    public void E2E_源端删除整个文件夹_目标端自建文件保留()
    {
        using var runner = NewRunner(SyncMode.ToRemote, "state-dirdelete");
        runner.Start();
        Assert.True(WaitUntil(() => runner.Status.State == SyncTaskState.Idle));

        Directory.CreateDirectory(L("资料"));
        File.WriteAllText(L("资料/同步内容.txt"), "synced");
        Assert.True(WaitUntil(() => File.ReadAllText(R("资料/同步内容.txt")) == "synced"));

        File.WriteAllText(R("资料/远程自建.txt"), "remote-only");
        Thread.Sleep(2500);   // 让自建文件的监听事件消化完（它不应被同步走）

        Directory.Delete(L("资料"), true);   // 源端删除整个文件夹

        Assert.True(WaitUntil(() => !File.Exists(R("资料/同步内容.txt"))), "已同步内容应随源端删除");
        Assert.True(File.Exists(R("资料/远程自建.txt")), "目标端自建文件必须保留（v1.8.1 目录删除保护）");
        Assert.True(Directory.Exists(R("资料")), "还有自建内容时文件夹必须保留");
    }

    [Fact]
    public void E2E_rename追踪_对端移动而非重拷()
    {
        using var runner = NewRunner(SyncMode.Bidirectional, "state-rename");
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
        var t = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);

        // 先各自落一份同名文件再启动（首同步即冲突：本地更新）
        File.WriteAllText(L("合同.txt"), "local-newest");
        File.SetLastWriteTimeUtc(L("合同.txt"), t.AddHours(5));
        File.WriteAllText(R("合同.txt"), "remote-older");
        File.SetLastWriteTimeUtc(R("合同.txt"), t.AddHours(1));

        using var runner = NewRunner(SyncMode.Bidirectional, "state-conflict");
        runner.Start();

        Assert.True(WaitUntil(() => File.ReadAllText(R("合同.txt")) == "local-newest"), "本地（较新）应胜出");
        Assert.True(WaitUntil(() => Directory.GetFiles(RemoteRoot, "合同.conflict-*.txt").Length == 1),
            "远程应留下旧版冲突副本");
        Assert.True(WaitUntil(() => Directory.GetFiles(
                Path.Combine(_root, "state-conflict", "history", "E2E"), "合同.*.txt").Length == 1),
            "历史库应存档败方旧版");
    }
}
