using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataSys.Core.Config;

/// <summary>tasks.json 读写。文件格式：{ "tasks": [ ... ] }，枚举以名称字符串落盘。</summary>
public static class TaskConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // 中文任务名/路径可读
        Converters = { new JsonStringEnumConverter() },
    };

    public static List<SyncTaskConfig> Load(string path)
    {
        if (!File.Exists(path))
            return [];
        var json = File.ReadAllText(path);
        var doc = JsonSerializer.Deserialize<ConfigFile>(json, Options);
        return doc?.Tasks ?? [];
    }

    public static void Save(string path, IEnumerable<SyncTaskConfig> tasks)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var json = JsonSerializer.Serialize(new ConfigFile(tasks.ToList()), Options);
        File.WriteAllText(path, json);
    }

    private sealed record ConfigFile(List<SyncTaskConfig> Tasks);
}
