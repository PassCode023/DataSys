using System.Runtime.InteropServices;
using DataSys.App;
using DataSys.App.UI;
using DataSys.Core.Config;
using DataSys.Core.Model;

namespace DataSys.Tests;

/// <summary>
/// v1.9.0 验收复核（2026-12-17）截图目检发现的两处缺陷的回归锁定——都落在自动门禁的盲区：
/// ① 日志窗体关闭了自动折行却只配了纵向滚动条：比窗口宽的日志行（时间前缀 + 文件路径/副本名）
///    右半截被切掉，鼠标永远看不到（截断门禁不查文本框内容）；
/// ② 任务列表在窗口缩小后残留一条多余的横向滚动条：原生 ListView 先按旧列宽判定「内容更宽」
///    弹出滚动条，随后列宽重算放得下了它也不自行收起，要等下一次定时刷新才消失
///    （门禁截图是空列表，不出现滚动条）。
/// </summary>
[Collection("ui-serial")]
public class AcceptanceV191Tests
{
    private const int GWL_STYLE = -16;
    private const long WS_HSCROLL = 0x00100000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [Fact]
    public void 日志窗体_长行自动折行_行尾不超出右缘()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var log = DesignSize.Form(new LogForm());
            log.StartPosition = FormStartPosition.Manual;
            log.Location = new Point(-20000, -20000);
            log.Size = log.MinimumSize;   // 最小窗宽 640：真实日志行（时间前缀 + 路径/副本名）轻易超出
            log.Show();
            Application.DoEvents();

            var box = log.ContentBox;   // v2.1 B4：正文改为 RichTextBox（保留折行语义）
            box.Text = new string('x', 400);   // 无空格长串：日志里的路径/文件名就是这种，折行必须按字符断
            Application.DoEvents();

            var tailLine = box.GetLineFromCharIndex(box.TextLength - 1);
            Assert.True(tailLine > 0,
                $"长行的最后一个字符仍停在首行（自动折行关闭、又没有横向滚动条），右半截在窗口里看不到");
        });
    }

    [Fact]
    public void 任务列表_窗口缩小后不残留横向滚动条()
    {
        LayoutGateTests.StaRun(() =>
        {
            var configs = new[]
            {
                new SyncTaskConfig("任务A", SyncMode.Bidirectional, @"D:\A", @"E:\B"),
                new SyncTaskConfig("任务B", SyncMode.ToRemote, @"D:\C", @"E:\D"),
            };
            using var main = DesignSize.Form(new MainForm());
            main.RefreshRows(configs);
            main.StartPosition = FormStartPosition.Manual;
            main.Location = new Point(-20000, -20000);
            main.Show();
            Application.DoEvents();
            var list = main.TaskList;

            main.Size = main.MinimumSize;
            Application.DoEvents();

            // 紧接着缩放断言：1 秒定时刷新会顺手清掉残留滚动条，那只是把问题掩盖到下一次缩放
            var sum = list.Columns.Cast<ColumnHeader>().Sum(c => c.Width);
            Assert.True(sum <= list.ClientSize.Width, $"列宽合计 {sum}px 超出客户宽 {list.ClientSize.Width}px");
            var style = GetWindowLong(list.Handle, GWL_STYLE);
            Assert.True((style & WS_HSCROLL) == 0,
                $"列宽合计 {sum}px 放得下（客户宽 {list.ClientSize.Width}px），窗口缩小后却残留一条横向滚动条");
        });
    }
}
