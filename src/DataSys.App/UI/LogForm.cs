using System.Globalization;

namespace DataSys.App.UI;

/// <summary>
/// 日志查看窗体（v2.1 B4 升级）：级别过滤（全部/警告和错误/仅错误）+ 搜索 + 日期下拉 +
/// 自动刷新（2 秒，仅可见时跑）+ 打开日志目录；正文 RichTextBox 按行着色（ERROR 红 / WARN 橙），
/// 尾部上限 5000 行并在顶部注明截断。
/// </summary>
public sealed class LogForm : Form
{
    private readonly RichTextBox _content = new()
    {
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = RichTextBoxScrollBars.Vertical,
        Font = UiTheme.MonoFont,
        WordWrap = true,   // 长行（时间前缀 + 路径/副本名）折行显示
        DetectUrls = false,
        BorderStyle = BorderStyle.FixedSingle,
    };
    private readonly ComboBox _level = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 130,
    };
    private readonly TextBox _search = new() { Width = 170, PlaceholderText = "搜索日志…" };
    private readonly ComboBox _date = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 150,
    };
    private readonly CheckBox _autoRefresh = new() { Text = "自动刷新", AutoSize = true, Checked = true };
    private readonly Button _btnOpenDir = new() { Text = "打开日志目录", AutoSize = true };
    private readonly System.Windows.Forms.Timer _autoTimer = new() { Interval = 2000 };
    private List<string> _allLines = [];

    private sealed record DateChoice(DateTime Date, string Text)
    {
        public override string ToString() => Text;
    }

    /// <summary>测试访问：当前显示内容 / 自动刷新计时器状态。</summary>
    internal string ContentText => _content.Text.TrimEnd('\r', '\n');

    internal RichTextBox ContentBox => _content;
    internal bool AutoRefreshTimerEnabled => _autoTimer.Enabled;

    public LogForm()
    {
        Text = "运行日志";
        MinimumSize = new Size(640, 360);
        Size = new Size(880, 540);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准（v1.6.0 高 DPI 适配）

        _level.Items.AddRange(["全部", "仅警告和错误", "仅错误"]);
        _level.SelectedIndex = 0;

        var searchGroup = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        searchGroup.Controls.AddRange([
            new Label { Text = "搜索：", AutoSize = true, Margin = new Padding(8, 7, 2, 3) },
            _search,
        ]);
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,   // 最小窗宽放不下时换行，不裁切（搜索标签与输入框成组换行）
            Padding = new Padding(8),
        };
        toolbar.Controls.AddRange([
            new Label { Text = "级别：", AutoSize = true, Margin = new Padding(3, 7, 2, 3) },
            _level,
            new Label { Text = "日期：", AutoSize = true, Margin = new Padding(8, 7, 2, 3) },
            _date,
            searchGroup,
            _autoRefresh,
            _btnOpenDir,
        ]);

        Controls.Add(_content);
        Controls.Add(toolbar);
        UiTheme.Apply(this);

        _level.SelectedIndexChanged += (_, _) => RefreshView();
        _search.TextChanged += (_, _) => RefreshView();
        _date.SelectedIndexChanged += (_, _) => { if (_date.SelectedIndex >= 0) LoadSelectedFile(); };
        _autoRefresh.CheckedChanged += (_, _) => UpdateAutoTimer();
        _autoTimer.Tick += (_, _) =>
        {
            if (Visible && _autoRefresh.Checked) LoadSelectedFile();
        };
        _btnOpenDir.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                System.Diagnostics.Process.Start("explorer.exe", AppPaths.LogDir);
            }
            catch
            {
                // 打不开日志目录不影响查看器
            }
        };

        RefreshDateChoices();
        LoadSelectedFile();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateAutoTimer();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _autoTimer.Dispose();
        base.Dispose(disposing);
    }

    private void UpdateAutoTimer()
    {
        if (Visible && _autoRefresh.Checked) _autoTimer.Start();
        else _autoTimer.Stop();
    }

    /// <summary>日期下拉：今天/昨天/前天优先命名，其余按日志文件日期列出（新在前）。</summary>
    private void RefreshDateChoices()
    {
        var today = DateTime.Today;
        var dates = new SortedSet<DateTime> { today };
        try
        {
            if (Directory.Exists(AppPaths.LogDir))
            {
                foreach (var file in Directory.GetFiles(AppPaths.LogDir, "sync-*.log"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (name.Length == 13 && name.StartsWith("sync-", StringComparison.OrdinalIgnoreCase)
                        && DateTime.TryParseExact(name[5..], "yyyyMMdd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var date))
                        dates.Add(date);
                }
            }
        }
        catch
        {
            // 枚举日志目录失败：只列今天
        }

        var keep = (_date.SelectedItem as DateChoice)?.Date ?? today;
        _date.Items.Clear();
        foreach (var date in dates.OrderByDescending(d => d))
        {
            var prefix = (today - date).Days switch { 0 => "今天 ", 1 => "昨天 ", 2 => "前天 ", _ => "" };
            _date.Items.Add(new DateChoice(date, prefix + date.ToString("yyyy-MM-dd")));
        }
        var wanted = _date.Items.Cast<DateChoice>().ToList().FindIndex(c => c.Date == keep);
        _date.SelectedIndex = wanted >= 0 ? wanted : 0;
    }

    private void LoadSelectedFile()
    {
        var date = (_date.SelectedItem as DateChoice)?.Date ?? DateTime.Today;
        var path = Path.Combine(AppPaths.LogDir, $"sync-{date:yyyyMMdd}.log");
        try
        {
            _allLines = File.Exists(path)
                ? File.ReadAllLines(path).ToList()
                : [$"{(date == DateTime.Today ? "今日" : date.ToString("yyyy-MM-dd"))}暂无日志：{path}"];
        }
        catch (Exception ex)
        {
            _allLines = [FailureText.Notice("读取日志失败", ex)];
        }
        RefreshView();
    }

    private void RefreshView()
    {
        var level = _level.SelectedIndex switch
        {
            1 => LogLevelFilter.WarnAndError,
            2 => LogLevelFilter.ErrorOnly,
            _ => LogLevelFilter.All,
        };
        var (lines, truncated) = LogViewFilter.Apply(_allLines, level, _search.Text);
        _content.SuspendLayout();
        _content.Clear();
        if (truncated)
            AppendLine("（日志较长，仅显示最近 5000 行；完整内容见日志文件）", UiTheme.TextSecondary);
        foreach (var line in lines)
        {
            var color = line.Contains("[ERROR]", StringComparison.Ordinal) ? UiTheme.Error
                : line.Contains("[WARN]", StringComparison.Ordinal) ? UiTheme.Warning
                : UiTheme.TextPrimary;
            AppendLine(line, color);
        }
        _content.SelectionStart = _content.TextLength;
        _content.ScrollToCaret();
        _content.ResumeLayout();
    }

    private void AppendLine(string line, Color color)
    {
        _content.SelectionStart = _content.TextLength;
        _content.SelectionLength = 0;
        _content.SelectionColor = color;
        _content.AppendText(line + Environment.NewLine);
    }
}
