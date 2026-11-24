using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataSys.Core.Config;

/// <summary>tasks.json 读写。文件格式：{ "Tasks": [ ... ] }，字段大小写不敏感（手写配置友好），枚举以名称字符串落盘。</summary>
public static class TaskConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // 中文任务名/路径可读
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,   // 手写配置按注释用小写 "tasks" 也能读
    };

    public static List<SyncTaskConfig> Load(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            var json = File.ReadAllText(path);
            var doc = JsonSerializer.Deserialize<ConfigFile>(json, Options);
            return doc?.Tasks ?? [];
        }
        catch (JsonException)
        {
            // 配置损坏（如写入中断电导致半截文件）：备份原件后按空配置启动，
            // 避免每次启动都报错且永远无法同步；用户可从 .bad-备份 找回或删除
            var backup = $"{path}.bad-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Move(path, backup); } catch { /* 备份失败保持原文件，下一轮照常报错 */ }
            return [];
        }
    }

    public static void Save(string path, IEnumerable<SyncTaskConfig> tasks)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var json = JsonSerializer.Serialize(new ConfigFile(tasks.ToList()), Options);
        // 原子替换：先写 .tmp 再替换。写入中断电只可能留下 .tmp 半截文件，
        // tasks.json 本体永远是完整的旧版或新版——损坏自愈只是兜底，源头不制造损坏。
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(path))
            File.Replace(tmp, path, null);   // 原子替换（无备份）
        else
            File.Move(tmp, path);
    }

    private sealed record ConfigFile(List<SyncTaskConfig> Tasks);
}
