namespace DataSys.App.UI;

/// <summary>日志查看窗体：最近日志 + 刷新 + 打开日志目录。</summary>
public sealed class LogForm : Form
{
    private readonly TextBox _content = new()
    {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Vertical,
        Font = UiTheme.MonoFont,
        WordWrap = true,   // v1.9.1：长日志行（时间前缀 + 路径/副本名）折行显示。此前关闭折行却只配了纵向滚动条，
                           // 比窗口宽的行右半截被切掉且鼠标看不到（最小窗宽下连「今日暂无日志：路径」都看不全）
    };
    private readonly Button _btnRefresh = new() { Text = "刷新", AutoSize = true };
    private readonly Button _btnOpenDir = new() { Text = "打开日志目录", AutoSize = true };

    public LogForm()
    {
        Text = "同步日志";
        MinimumSize = new Size(640, 360);
        Size = new Size(860, 520);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = false,
            Padding = new Padding(8),
        };
        toolbar.Controls.AddRange([_btnRefresh, _btnOpenDir]);

        Controls.Add(_content);
        Controls.Add(toolbar);
        UiTheme.Apply(this);

        _btnRefresh.Click += (_, _) => LoadLog();
        _btnOpenDir.Click += (_, _) =>
        {
            System.Diagnostics.Process.Start("explorer.exe", AppPaths.LogDir);
        };

        LoadLog();
    }

    private void LoadLog()
    {
        var today = Path.Combine(AppPaths.LogDir, $"sync-{DateTime.Now:yyyyMMdd}.log");
        try
        {
            _content.Text = File.Exists(today)
                ? string.Join(Environment.NewLine, File.ReadAllLines(today).TakeLast(500))
                : $"今日暂无日志：{today}";
        }
        catch (Exception ex)
        {
            _content.Text = FailureText.Notice("读取日志失败", ex);
        }
    }

    /// <summary>日志框文本（测试断言读取失败时的提示）。</summary>
    internal string ContentText => _content.Text;
}
