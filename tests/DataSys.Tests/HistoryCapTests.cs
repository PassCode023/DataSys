using DataSys.App;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.History;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>v2.0.0 S2-b：历史库总量上限（HistoryMaxMB，默认 2048，0=不限）。
/// 超限按归档时间从旧到新删，每个文件至少保留 1 份；配置可往返，界面可夹取。</summary>
public class HistoryCapTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"datasync-hcap-{Guid.NewGuid():N}");
    private string L(string rel) => Path.Combine(_root, "L", rel.Replace('/', Path.DirectorySeparatorChar));

    private HistoryStore NewStore(long maxTotalBytes)
        => new(Path.Combine(_root, "hist"), "任务A", maxVersions: 100,
            TimeSpan.FromDays(3650), maxTotalBytes: maxTotalBytes);

    private void WriteVersion(HistoryStore hist, string rel, string content, DateTime stamp)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(L(rel))!);
        File.WriteAllText(L(rel), content);
        Assert.True(hist.Archive(_root + "\\L", rel, stamp).Ok);
    }

    [Fact]
    public void 超总量_最旧的版本先删_其余保留()
    {
        try
        {
            var hist = NewStore(maxTotalBytes: 400);
            var t = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
            WriteVersion(hist, "a.txt", new string('a', 100), t.AddHours(1));
            WriteVersion(hist, "a.txt", new string('b', 100), t.AddHours(2));
            WriteVersion(hist, "a.txt", new string('c', 100), t.AddHours(3));
            WriteVersion(hist, "b.txt", new string('d', 100), t.AddHours(4));   // 合计 400 = 上限，不删
            var mid = Directory.GetFiles(Path.Combine(_root, "hist", "任务A"), "a.*.txt").Length;
            Assert.Equal(3, mid);

            WriteVersion(hist, "b.txt", new string('e', 100), t.AddHours(5));   // 500 > 400：最旧的 a@t1 被删

            var aFiles = Directory.GetFiles(Path.Combine(_root, "hist", "任务A"), "a.*.txt");
            Assert.Equal(2, aFiles.Length);   // a@t1 已删，a@t2/a@t3 保留
            var bFiles = Directory.GetFiles(Path.Combine(_root, "hist", "任务A"), "b.*.txt");
            Assert.Equal(2, bFiles.Length);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 每个文件至少保留一份_只剩一份时宁超限不删()
    {
        try
        {
            var hist = NewStore(maxTotalBytes: 50);
            WriteVersion(hist, "big.dat", new string('x', 500), new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc));

            var files = Directory.GetFiles(Path.Combine(_root, "hist", "任务A"), "big.*.dat");
            Assert.Single(files);   // 唯一版本保留（超限也保留）
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 上限为零_不限制()
    {
        try
        {
            var hist = NewStore(maxTotalBytes: 0);
            WriteVersion(hist, "big.dat", new string('x', 5000), new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc));
            Assert.Single(Directory.GetFiles(Path.Combine(_root, "hist", "任务A")));
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 默认上限2048MB_配置可往返()
    {
        Assert.Equal(2048, new SyncTaskConfig("甲", SyncMode.Bidirectional, @"D:\a", @"E:\b").HistoryMaxMB);

        var path = Path.Combine(_root, "tasks.json");
        try
        {
            TaskConfigStore.Save(path, [new SyncTaskConfig("乙", SyncMode.ToRemote, @"D:\a", @"E:\b") { HistoryMaxMB = 512 }]);
            var loaded = TaskConfigStore.Load(path);
            Assert.Equal(512, loaded[0].HistoryMaxMB);
        }
        finally { try { Directory.Delete(_root, recursive: true); } catch { } }
    }

    [Fact]
    public void 编辑对话框_总量上限越界夹取到界面范围()
    {
        LayoutGateTests.StaRun(() =>
        {
            var cfg = new SyncTaskConfig("丙", SyncMode.Bidirectional, @"D:\a", @"E:\b") { HistoryMaxMB = 9_999_999 };
            using var dlg = DesignSize.Form(new TaskEditDialog(existing: cfg));
            Assert.Equal(1_000_000m, dlg.HistMbBox.Value);   // 手写配置越界 → 夹到界面最大值
        });
    }
}
