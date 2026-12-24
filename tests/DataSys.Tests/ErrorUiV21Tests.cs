using DataSys.App.Gate;
using DataSys.App.UI;
using DataSys.Core.Exec;

namespace DataSys.Tests;

/// <summary>
/// v2.1 B4：报错界面——DescribeAdvice 判定表、UiError 对话框四要素与复制详情文本、
/// LogViewFilter 级别/搜索/5000 行截断、日志窗口自动刷新停表、RichTextBox 可读性门禁。
/// </summary>
[Collection("ui-serial")]
public class ErrorUiV21Tests
{
    private static IOException Io(uint hresult, string message = "x") => new(message, unchecked((int)hresult));

    [Fact]
    public void DescribeAdvice_按错误类型给出可行动建议()
    {
        Assert.Contains("关闭正在使用该文件的程序", SyncExecutor.DescribeAdvice(Io(0x80070020)));
        Assert.Contains("关闭正在使用该文件的程序", SyncExecutor.DescribeAdvice(Io(0x80070021)));
        Assert.Contains("只读属性与共享权限", SyncExecutor.DescribeAdvice(Io(0x80070005)));
        Assert.Contains("缩短文件或文件夹路径", SyncExecutor.DescribeAdvice(Io(0x800700CE)));
        Assert.Contains("清理磁盘空间", SyncExecutor.DescribeAdvice(Io(0x80070070)));
        foreach (var code in new[] { 0x80070013, 0x80070015, 0x80070035, 0x80070040, 0x8007003B })
            Assert.Contains("检查网络盘或共享连接", SyncExecutor.DescribeAdvice(Io(code)));
        Assert.Contains("检查磁盘或文件完整性", SyncExecutor.DescribeAdvice(Io(0x80070570)));
        Assert.Contains("检查路径是否存在", SyncExecutor.DescribeAdvice(new DirectoryNotFoundException("找不到目录")));
        Assert.Contains("检查路径是否存在", SyncExecutor.DescribeAdvice(new FileNotFoundException("找不到文件")));
        var unknown = SyncExecutor.DescribeAdvice(new Exception("未知错误"));
        Assert.Contains("运行日志", unknown);
        Assert.Contains("立即重试", unknown);   // v2.2.0：建议里点名的按钮与界面上同名（原「重新扫描同步」）
        Assert.Contains("立即重试", SyncExecutor.DescribeAdvice(Io(0x80070020)));
    }

    [Fact]
    public void UiError_复制详情文本含编号标题原因建议完整异常与环境信息()
    {
        Exception ex;
        try
        {
            ThrowNested();
            throw new InvalidOperationException("不可达");
        }
        catch (Exception caught)
        {
            ex = caught;
        }
        var reason = SyncExecutor.DescribeFailure(ex, includePath: true);
        var advice = SyncExecutor.DescribeAdvice(ex);
        var text = UiError.BuildDetailText("E-0042", "保存任务配置失败", reason, advice, ex);

        Assert.Contains("编号：E-0042", text);
        Assert.Contains("标题：保存任务配置失败", text);
        Assert.Contains("原因：", text);
        Assert.Contains("建议：", text);
        Assert.Contains("System.InvalidOperationException: 外层", text);
        Assert.Contains("System.ArgumentException: 内层", text);
        Assert.Contains("at DataSys.Tests.ErrorUiV21Tests.ThrowNested()", text);
        Assert.Contains("环境信息：", text);
        Assert.Contains("版本：v", text);
        Assert.Contains("系统：", text);
        Assert.Contains(".NET：", text);
        Assert.Contains("数据根：", text);
        Assert.Contains("程序目录：", text);
        Assert.Contains("命令行：", text);
    }

    private static void ThrowNested()
    {
        try
        {
            throw new ArgumentException("内层");
        }
        catch (Exception inner)
        {
            throw new InvalidOperationException("外层", inner);
        }
    }

    [Fact]
    public void UiError_对话框展示四要素且按钮齐全() => LayoutGateTests.StaRun(() =>
    {
        using var dialog = new UiError("界面操作出错", "没有访问权限：C:\\数据", "检查文件只读属性与共享权限", "E-0007", "详情文本");
        Assert.Equal("界面操作出错", dialog.TitleText);
        Assert.Contains("E-0007", dialog.CodeText);
        Assert.Contains("反馈问题时请提供此编号", dialog.CodeText);
        Assert.Equal("详情文本", dialog.DetailText);
        var buttons = dialog.Controls.Cast<Control>()
            .SelectMany(c => new[] { c }.Concat(c.Controls.Cast<Control>()))
            .OfType<Button>().Select(b => b.Text).ToList();
        Assert.Contains("关闭", buttons);
        Assert.Contains("复制详情", buttons);
        Assert.Contains("打开日志目录", buttons);
    });

    [Fact]
    public void LogViewFilter_级别过滤_大小写不敏感搜索_超长截断保留最近5000行()
    {
        var lines = new List<string>
        {
            "2026-12-22 08:00:00.000 [INFO] 任务启动",
            "2026-12-22 08:00:01.000 [WARN] 重试一次",
            "2026-12-22 08:00:02.000 [ERROR] 通道错误",
        };
        var all = LogViewFilter.Apply(lines, LogLevelFilter.All, null);
        Assert.Equal(3, all.Lines.Count);
        Assert.False(all.Truncated);

        var warnError = LogViewFilter.Apply(lines, LogLevelFilter.WarnAndError, null);
        Assert.Equal(2, warnError.Lines.Count);
        Assert.DoesNotContain(warnError.Lines, l => l.Contains("[INFO]"));

        var errorOnly = LogViewFilter.Apply(lines, LogLevelFilter.ErrorOnly, null);
        Assert.Equal(["2026-12-22 08:00:02.000 [ERROR] 通道错误"], errorOnly.Lines.ToArray());

        var searched = LogViewFilter.Apply(lines, LogLevelFilter.All, "通道错误");
        Assert.Single(searched.Lines);
        var caseInsensitive = LogViewFilter.Apply(lines, LogLevelFilter.All, "TASK");   // 无匹配
        Assert.Empty(caseInsensitive.Lines);
        Assert.Single(LogViewFilter.Apply(["hello WORLD"], LogLevelFilter.All, "world").Lines);

        var many = Enumerable.Range(0, LogViewFilter.MaxDisplayLines + 7).Select(i => $"line-{i}").ToList();
        var capped = LogViewFilter.Apply(many, LogLevelFilter.All, null);
        Assert.Equal(LogViewFilter.MaxDisplayLines, capped.Lines.Count);
        Assert.True(capped.Truncated);
        Assert.Equal("line-7", capped.Lines[0]);   // 保留最近的 5000 行
        Assert.Equal($"line-{LogViewFilter.MaxDisplayLines + 6}", capped.Lines[^1]);
    }

    [Fact]
    public void 日志窗体_自动刷新仅可见时运行() => LayoutGateTests.StaRun(() =>
    {
        using var form = new LogForm { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000) };
        Assert.False(form.AutoRefreshTimerEnabled);   // 未显示不跑
        form.Show();
        Application.DoEvents();
        Assert.True(form.AutoRefreshTimerEnabled);    // 可见默认开启
        form.Visible = false;
        Application.DoEvents();
        Assert.False(form.AutoRefreshTimerEnabled);   // 隐藏即停
    });

    [Fact]
    public void 可读性门禁_RichTextBox不折行且无横向滚动条_违规_折行后不违规() => LayoutGateTests.StaRun(() =>
    {
        using var form = new TestHostForm { Size = new Size(400, 300) };
        var box = new RichTextBox
        {
            ReadOnly = true,
            WordWrap = false,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            Location = new Point(10, 10),
            Size = new Size(300, 100),
        };
        form.Controls.Add(box);
        Assert.Contains(LayoutOverlapScanner.ScanTruncations(form), t => t.Control.Contains("可读性"));
        box.WordWrap = true;
        Assert.DoesNotContain(LayoutOverlapScanner.ScanTruncations(form), t => t.Control.Contains("可读性"));
    });
}
