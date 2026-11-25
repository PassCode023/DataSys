using DataSys.App;

namespace DataSys.Tests;

/// <summary>
/// v1.7.1 便携模式：配置/状态/日志默认随 exe 所在目录走（&lt;exe目录&gt;\DataSys\），
/// 不再写 %APPDATA%。优先级：DATASYS_HOME（沙盒重定向，保持不变）&gt; 便携根（exe 目录可写时）
/// &gt; 回退 %APPDATA%（目录不可写，如 Program Files）。首次便携运行把 legacy 根
/// （%APPDATA%\DataSys，可由 DATASYS_LEGACY_HOME 重定向）的 tasks.json + state 整体迁入——
/// 不迁移就会重演「重启丢基线」。迁移是「复制 → 校验 → 旧配置改名归档」，旧数据始终不删除；
/// 迁移中途失败整轮回退 legacy，绝不带半截数据启动。
/// </summary>
public class AppPathsV17Tests : IDisposable
{
    private readonly string _baseDir = Mk("base");
    private readonly string _legacy = Mk("legacy");

    private static string Mk(string tag)
        => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"datasync-portable-{tag}-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        foreach (var d in new[] { _baseDir, _legacy })
            try { Directory.Delete(d, true); } catch { }
    }

    private void SeedLegacy(string taskName = "新任务")
    {
        File.WriteAllText(Path.Combine(_legacy, "tasks.json"), $$"""{ "Tasks": [ { "Name": "{{taskName}}" } ] }""");
        var state = Directory.CreateDirectory(Path.Combine(_legacy, "state"));
        File.WriteAllText(Path.Combine(state.FullName, "baseline.db"), "db");
    }

    [Fact]
    public void DATASYS_HOME非空时_直接生效_不迁移不便携()
    {
        SeedLegacy();
        var env = Mk("env");
        Directory.CreateDirectory(env);

        var root = AppPaths.ResolveRoot(envHome: env, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

        Assert.Equal(env, root);
        Assert.False(Directory.Exists(Path.Combine(_baseDir, "DataSys")), "env 重定向时不建便携目录");
        Assert.True(File.Exists(Path.Combine(_legacy, "tasks.json")), "legacy 数据原样保留");
    }

    [Fact]
    public void 目录可写时_便携根为exe目录下的DataSys子目录()
    {
        var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

        Assert.Equal(Path.Combine(_baseDir, "DataSys"), root);
    }

    [Fact]
    public void 目录不可写时_回退legacy根_且不动任何数据()
    {
        SeedLegacy();
        var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: false);

        Assert.Equal(_legacy, root);
        Assert.False(Directory.Exists(Path.Combine(_baseDir, "DataSys")));
    }

    [Fact]
    public void 首次便携运行_legacy配置与状态复制迁入_旧配置改名归档_旧状态保留作备份()
    {
        SeedLegacy();
        Directory.CreateDirectory(Path.Combine(_legacy, "logs"));
        File.WriteAllText(Path.Combine(_legacy, "logs", "sync-20261124.log"), "log");

        var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

        Assert.Equal(Path.Combine(_baseDir, "DataSys"), root);
        Assert.Contains("新任务", File.ReadAllText(Path.Combine(root, "tasks.json")));
        Assert.True(File.Exists(Path.Combine(root, "state", "baseline.db")), "基线库必须随迁（否则丢基线重演）");
        // 旧数据只归档、不删除：迁移之后出了任何问题，用户在原目录里还找得回原件
        var archived = Directory.GetFiles(_legacy, "tasks.json.migrated-*").SingleOrDefault();
        Assert.NotNull(archived);
        Assert.Contains("新任务", File.ReadAllText(archived!));
        Assert.False(File.Exists(Path.Combine(_legacy, "tasks.json")), "legacy 不再有生效配置（旧版本 exe 不会拿着过期配置继续跑）");
        Assert.True(File.Exists(Path.Combine(_legacy, "state", "baseline.db")), "legacy 基线保留作备份");
        Assert.True(File.Exists(Path.Combine(_legacy, "logs", "sync-20261124.log")), "日志不迁移（临时数据）");
    }

    [Fact]
    public void 复制旧配置失败_回退legacy根_legacy完好且便携不留配置()
    {
        SeedLegacy();
        // 独占占住 legacy 配置：基线库已复制成功，但 tasks.json 复制必失败 → 必须整轮回退 legacy
        using (new FileStream(Path.Combine(_legacy, "tasks.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

            Assert.Equal(_legacy, root);
        }
        Assert.True(File.Exists(Path.Combine(_legacy, "tasks.json")), "迁移失败时 legacy 配置完好");
        Assert.True(File.Exists(Path.Combine(_legacy, "state", "baseline.db")), "迁移失败时 legacy 基线完好");
        Assert.False(File.Exists(Path.Combine(_baseDir, "DataSys", "tasks.json")), "便携目录绝不留配置（否则下次启动被当成「便携已就绪」）");
        Assert.Empty(Directory.GetFiles(Path.Combine(_baseDir, "DataSys"), "tasks.json*"));   // 失败后连中间文件也不留
    }

    [Fact]
    public void 上次迁移中途被杀_留下的中间文件不被采信_本次正常完成且清掉残留()
    {
        SeedLegacy();
        var root = Path.Combine(_baseDir, "DataSys");
        Directory.CreateDirectory(Path.Combine(root, "state"));
        // 上次迁移在写配置途中被杀/断电：便携目录里只剩没写完的中间文件
        File.WriteAllText(Path.Combine(root, "tasks.json.migrating"), "{ \"Tasks\": [ { \"Name\": \"没写");

        var resolved = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

        Assert.Equal(root, resolved);
        Assert.Contains("新任务", File.ReadAllText(Path.Combine(root, "tasks.json")));
        Assert.Equal(["tasks.json"], Directory.GetFiles(root, "tasks.json*").Select(Path.GetFileName));
    }

    [Fact]
    public void 归档旧配置失败_便携配置已完整校验_仍采用便携根()
    {
        SeedLegacy();
        // 只读共享占住 legacy 配置：能读（复制成功）但不能改名（归档失败）
        using (new FileStream(Path.Combine(_legacy, "tasks.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

            Assert.Equal(Path.Combine(_baseDir, "DataSys"), root);
            Assert.Contains("新任务", File.ReadAllText(Path.Combine(root, "tasks.json")));
        }
    }

    [Fact]
    public void 再次运行_便携已有配置_不重复迁移不覆盖()
    {
        SeedLegacy();
        var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);
        File.WriteAllText(Path.Combine(root, "tasks.json"), "{ \"Tasks\": [ { \"Name\": \"用户改过的配置\" } ] }");

        var again = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

        Assert.Equal(root, again);
        Assert.Contains("用户改过的配置", File.ReadAllText(Path.Combine(again, "tasks.json")));   // 便携配置不被覆盖
    }

    [Fact]
    public void 迁移中途失败_回退legacy根_数据完好_便携无半截配置()
    {
        SeedLegacy();
        // 占住 legacy 基线库：state 复制必失败 → 本轮整轮回退 legacy
        using (new FileStream(Path.Combine(_legacy, "state", "baseline.db"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var root = AppPaths.ResolveRoot(envHome: null, baseDirectory: _baseDir, legacyRoot: _legacy, baseDirectoryWritable: true);

            Assert.Equal(_legacy, root);
        }
        Assert.True(File.Exists(Path.Combine(_legacy, "tasks.json")), "迁移失败时 legacy 配置完好");
        Assert.True(File.Exists(Path.Combine(_legacy, "state", "baseline.db")), "迁移失败时 legacy 基线完好");
        Assert.False(File.Exists(Path.Combine(_baseDir, "DataSys", "tasks.json")), "便携目录绝不留半截配置");
    }
}
