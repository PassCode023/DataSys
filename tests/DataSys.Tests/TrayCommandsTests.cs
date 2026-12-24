using DataSys.App;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Logging;
using DataSys.Core.Model;
using DataSys.Core.Runtime;

namespace DataSys.Tests;

/// <summary>v2.0.0 S1-c：托盘菜单命令的处理逻辑（从 TrayContext 提取为可注入单元）。
/// TrayContext 本身在测试进程里不可构造（会抢全局单实例互斥体），命令逐条在这里测。</summary>
[Collection("ui-serial")]
public class TrayCommandsTests
{
    private sealed class LogSpy : ISyncLogger
    {
        public readonly List<string> Lines = new();
        public void Info(string message) => Lines.Add(message);
        public void Warn(string message) => Lines.Add(message);
        public void Error(string message) => Lines.Add(message);
    }

    // ---------- 开机自启 ----------

    [Fact]
    public void 开机自启_成功_勾选目标态_无错误弹窗()
    {
        bool? applied = null;
        var boxed = new List<(string Headline, Exception Ex)>();
        var cmd = new TrayCommands((_, _, _) => { }, (h, ex) => boxed.Add((h, ex)), setAutostart: v => applied = v);
        bool? checkedState = null;
        cmd.SetAutostart(true, v => checkedState = v);
        Assert.True(applied);
        Assert.True(checkedState);
        Assert.Empty(boxed);
    }

    [Fact]
    public void 开机自启_失败_回滚勾选_弹错带原始异常()
    {
        var rolls = new List<bool>();
        (string Headline, Exception Ex)? boxed = null;
        var cmd = new TrayCommands((_, _, _) => { }, (h, ex) => boxed = (h, ex),
            setAutostart: _ => throw new IOException("注册表拒绝"));
        cmd.SetAutostart(true, v => rolls.Add(v));
        Assert.Equal([true, false], rolls);          // 先设目标态，失败回滚
        Assert.NotNull(boxed);
        Assert.Contains("设置开机自动启动失败", boxed!.Value.Headline);
        Assert.Contains("注册表拒绝", boxed.Value.Ex.Message);   // 原始异常交给 UiError 记编号/堆栈
    }

    // ---------- 全部暂停 / 恢复 / 全部立即同步（真实编排器，%TEMP% 沙盒） ----------

    [Fact]
    public void 全部暂停恢复_与全部立即同步的暂停气泡_走真实编排器()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datasync-traycmd-{Guid.NewGuid():N}");
        var local = Path.Combine(root, "L");
        var remote = Path.Combine(root, "R");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(remote);
        var configPath = Path.Combine(root, "tasks.json");
        TaskConfigStore.Save(configPath, [new SyncTaskConfig("托盘任务", SyncMode.Bidirectional, local, remote)]);
        var log = new LogSpy();
        var orchestrator = new SyncOrchestrator(configPath, Path.Combine(root, "state"), log);
        try
        {
            orchestrator.StartAll();
            var runner = orchestrator.Find("托盘任务")!;
            var balloons = new List<(string Text, System.Windows.Forms.ToolTipIcon Icon, string? Title)>();
            var cmd = new TrayCommands((text, icon, title) => balloons.Add((text, icon, title)), (_, _) => { });

            cmd.PauseAll(orchestrator.Tasks);
            Assert.Equal(SyncTaskState.Paused, runner.Status.State);

            cmd.SyncNowAll(orchestrator.Tasks);          // 暂停中被拒：气泡明确告知，不再静默
            _ = balloons.Count;                          // 拒绝发生在 TryTriggerNow 内部，等一拍确认状态仍暂停
            Assert.Equal(SyncTaskState.Paused, runner.Status.State);
            Assert.Contains(balloons, b => b.Text.Contains("1 个任务已暂停") && b.Text.Contains("恢复"));

            cmd.ResumeAll(orchestrator.Tasks);
            Assert.NotEqual(SyncTaskState.Paused, runner.Status.State);
        }
        finally
        {
            orchestrator.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ---------- 退出序列 / 关于 / 显示并激活 ----------

    [Fact]
    public void 退出序列_托盘隐藏_主窗关闭_编排器释放_单实例门最后释放()
    {
        var order = new List<string>();
        TrayCommands.ExitSequence(() => order.Add("tray"), () => order.Add("main"),
            () => order.Add("orchestrator"), () => order.Add("gate"));
        Assert.Equal(["tray", "main", "orchestrator", "gate"], order);
    }

    [Fact]
    public void 关于文案_含版本号与三种模式()
    {
        var text = TrayCommands.AboutText;
        Assert.Contains(AppInfo.DisplayVersion, text);
        Assert.Contains("双向", text);
        Assert.Contains("本地同步", text);
        Assert.Contains("远程同步", text);
    }

    [Fact]
    public void 显示并激活_窗体可见且恢复正常窗口态()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var form = new Form { WindowState = FormWindowState.Minimized };
            TrayCommands.ShowAndActivate(form);
            Assert.True(form.Visible);
            Assert.Equal(FormWindowState.Normal, form.WindowState);
        });
    }

    // ---------- 气泡节流（注入时钟） ----------

    [Fact]
    public void 气泡_同一签名不重复_新签名30秒内抑制_超时放行_清零恢复资格()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        var t = new BalloonThrottler(() => now);
        Assert.True(t.ShouldShow("A=1"));      // 首次：弹
        Assert.False(t.ShouldShow("A=1"));     // 同一批失败重试：不弹
        now += TimeSpan.FromSeconds(10);
        Assert.False(t.ShouldShow("B=2"));     // 新失败但 30 秒内：不弹
        now += TimeSpan.FromSeconds(21);       // 距上次 31 秒
        Assert.True(t.ShouldShow("B=2"));      // 放行
        Assert.False(t.ShouldShow("B=2"));
        Assert.False(t.ShouldShow(""));        // 空签名=全部恢复：不弹且清状态
        now += TimeSpan.FromSeconds(31);
        Assert.True(t.ShouldShow("C=3"));      // 恢复后新失败：重新获得资格
    }
}
