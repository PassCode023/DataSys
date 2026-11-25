namespace DataSys.App;

/// <summary>
/// 应用数据目录约定（v1.7.1 便携模式）：配置/状态/日志默认随 exe 走（&lt;exe目录&gt;\DataSys\）。
/// 优先级：DATASYS_HOME 环境变量（沙盒重定向）&gt; 便携根（exe 目录可写时）&gt; 回退 %APPDATA%\DataSys
/// （exe 目录不可写，如 Program Files）。首次便携运行把 legacy 根的 tasks.json + state 复制迁入
/// （基线随迁，不重演「重启丢基线」）；旧数据只归档、不删除，迁移中途失败整轮回退 legacy，
/// 绝不带半截数据启动。
/// legacy 根可用 DATASYS_LEGACY_HOME 重定向（默认 %APPDATA%\DataSys；沙盒测试用）。
/// </summary>
public static class AppPaths
{
    public static string Root { get; } = Resolve();

    public static string ConfigPath => Path.Combine(Root, "tasks.json");
    public static string StateDir => Path.Combine(Root, "state");
    public static string LogDir => Path.Combine(Root, "logs");

    private static string Resolve()
    {
        var legacy = Environment.GetEnvironmentVariable("DATASYS_LEGACY_HOME");
        if (string.IsNullOrWhiteSpace(legacy))
            legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DataSys");
        var baseDir = AppContext.BaseDirectory;
        return ResolveRoot(
            Environment.GetEnvironmentVariable("DATASYS_HOME"),
            baseDir,
            legacy,
            IsDirectoryWritable(baseDir));
    }

    /// <summary>写探针：目录可建可删临时文件才算可写（只读共享/Program Files 等回退 %APPDATA%）。</summary>
    internal static bool IsDirectoryWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".datasync-write-probe");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>根目录裁决（envHome → 便携 → legacy；迁移失败回退 legacy）。测试直接注入参数。</summary>
    internal static string ResolveRoot(string? envHome, string baseDirectory, string legacyRoot, bool baseDirectoryWritable)
    {
        if (!string.IsNullOrWhiteSpace(envHome))
            return envHome;   // 沙盒重定向：原样生效，不迁移不便携
        if (!baseDirectoryWritable)
            return legacyRoot;   // exe 目录不可写：留在 %APPDATA%，数据不动

        var portable = Path.Combine(baseDirectory, "DataSys");
        var portableTasks = Path.Combine(portable, "tasks.json");
        if (File.Exists(portableTasks))
            return portable;   // 便携已就绪（含已迁移/用户自建），原样使用

        var legacyTasks = Path.Combine(legacyRoot, "tasks.json");
        if (!File.Exists(legacyTasks))
            return portable;   // 全新部署：无可迁移数据，按空配置启动

        // 配置先写进中间文件、逐字节校验后再改名为 tasks.json：最终文件名下只可能是完整且校验过的内容。
        // 复制途中被杀/断电只会留下中间文件，它永远不会被当成「便携已就绪」（上次留下的也会在这里被覆盖或清掉）
        var migratingTasks = portableTasks + ".migrating";
        try
        {
            // 首次便携运行：先复制基线库，再复制配置并逐字节校验。旧数据全程只读——
            // 任何一步失败 legacy 原封不动，本轮继续用 legacy
            var legacyState = Path.Combine(legacyRoot, "state");
            if (Directory.Exists(legacyState))
                CopyDirectory(legacyState, Path.Combine(portable, "state"));
            Directory.CreateDirectory(portable);
            File.Copy(legacyTasks, migratingTasks, overwrite: true);
            if (!File.ReadAllBytes(migratingTasks).AsSpan().SequenceEqual(File.ReadAllBytes(legacyTasks)))
                throw new IOException("tasks.json 复制不完整");
            File.Move(migratingTasks, portableTasks);   // 同卷改名是原子的：发布只发生在校验通过之后
        }
        catch
        {
            // 迁移失败（文件被占用/权限等）：整轮回退 legacy，数据完好，下次运行自动重试；
            // 便携目录里本次写出的文件都要清掉，否则下次启动会把没校验过的副本当成「便携已就绪」
            try { File.Delete(migratingTasks); } catch { }
            try { File.Delete(portableTasks); } catch { }
            return legacyRoot;
        }

        // 迁移完成的标记：旧配置改名归档（不删除）。失败也不影响本次——便携配置已完整校验，
        // 下次启动走「便携已就绪」；只是 legacy 里会多留一份过期配置
        try { File.Move(legacyTasks, $"{legacyTasks}.migrated-{DateTime.Now:yyyyMMdd-HHmmss}"); } catch { }
        return portable;
    }

    /// <summary>递归复制目录（迁移旧数据用：只复制，源目录不动）。</summary>
    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
    }
}
