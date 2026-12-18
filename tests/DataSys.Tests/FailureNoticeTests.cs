using DataSys.App;
using DataSys.App.UI;
using DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>
/// 面向用户的失败提示（v1.7.3）：凡是给用户看的异常一律经 DescribeFailure 翻译——
/// 日志窗口、勾选内容对话框、启动失败/开机自启失败等弹窗，不再出现英文原文。
/// </summary>
[Collection("ui-serial")]
public class FailureNoticeTests
{
    [Fact]
    public void 提示文本_标题加直白中文原因_不是英文原文()
        => Assert.Equal("启动同步任务失败：文件正被其他程序占用，暂时无法读写",
            FailureText.Notice("启动同步任务失败",
                new IOException("The process cannot access the file 'D:\\同步盘\\季度报告（最终版）.docx' because it is being used by another process.",
                    unchecked((int)0x80070020))));

    [Fact]
    public void 日志窗口_日志文件被占用_显示中文原因而非英文异常()
    {
        LayoutGateTests.StaRun(() =>
        {
            var today = Path.Combine(AppPaths.LogDir, $"sync-{DateTime.Now:yyyyMMdd}.log");
            Directory.CreateDirectory(AppPaths.LogDir);
            File.WriteAllText(today, "line");
            using var hold = new FileStream(today, FileMode.Open, FileAccess.Read, FileShare.None);   // 独占：读不出来
            using var form = DesignSize.Form(new LogForm());

            Assert.Equal("读取日志失败：文件正被其他程序占用，暂时无法读写", form.ContentText);
        });
    }

    [Fact]
    public void 勾选内容对话框_目录无权读取_显示中文原因而非英文异常()
    {
        var root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "System Volume Information");
        try { Directory.EnumerateFileSystemEntries(root).FirstOrDefault(); return; }   // 当前账号读得到（如 SYSTEM）：场景不成立
        catch (UnauthorizedAccessException) { }

        LayoutGateTests.StaRun(() =>
        {
            using var dialog = new FolderPickDialog(localPathGet: () => root);

            Assert.StartsWith("读取失败：", dialog.PathLabelText);
            Assert.Contains("没有访问权限", dialog.PathLabelText);
            Assert.DoesNotContain("Access to the path", dialog.PathLabelText);
        });
    }
}
