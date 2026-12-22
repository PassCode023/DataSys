using System.Runtime.InteropServices;
using System.Text;
using DataSys.Core.Exec;
using DataSys.Core.Logging;

namespace DataSys.App.UI;

/// <summary>
/// v2.1 B4：统一错误对话框（四要素：编号 / 中文原因 / 建议 / 打开日志目录 + 复制详情）。
/// 旧实现所有错误弹窗只有「确定」——用户不知道怎么处理、去哪看日志、开发者也对不上编号。
/// </summary>
public sealed class UiError : Form
{
    private readonly Label _title;
    private readonly Label _codeLabel;
    private readonly Font _titleFont;
    private readonly string _detailText;

    internal string TitleText => _title.Text;
    internal string CodeText => _codeLabel.Text;
    internal string DetailText => _detailText;

    internal UiError(string headline, string reason, string advice, string code, string detailText)
    {
        _detailText = detailText;
        Text = "错误";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);   // 96 DPI 设计基准
        ClientSize = new Size(620, 360);
        MinimumSize = new Size(560, 360);

        var titleWidth = new Size(520, 0);
        _titleFont = new Font(UiTheme.UiFont.FontFamily, 10.5F, FontStyle.Bold);
        _title = new Label
        {
            Text = headline,
            AutoSize = true,
            MaximumSize = titleWidth,
            Font = _titleFont,
            ForeColor = UiTheme.Error,
            Margin = new Padding(3, 0, 3, 10),
        };
        var reasonLabel = new Label
        {
            Text = "原因：" + reason,
            AutoSize = true,
            MaximumSize = titleWidth,
            Margin = new Padding(3, 0, 3, 8),
        };
        var adviceLabel = new Label
        {
            Text = "建议：" + advice,
            AutoSize = true,
            MaximumSize = titleWidth,
            Margin = new Padding(3, 0, 3, 8),
        };
        _codeLabel = new Label
        {
            Text = $"编号：{code}（反馈问题时请提供此编号，并可在日志目录找到对应记录）",
            AutoSize = true,
            MaximumSize = titleWidth,
            ForeColor = UiTheme.TextSecondary,
            Margin = new Padding(3, 0, 3, 8),
        };

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoScroll = true,
            Padding = new Padding(16, 16, 16, 6),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 4; i++) body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.Controls.Add(_title, 0, 0);
        body.Controls.Add(reasonLabel, 0, 1);
        body.Controls.Add(adviceLabel, 0, 2);
        body.Controls.Add(_codeLabel, 0, 3);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(12),
            WrapContents = false,
        };
        var btnClose = new Button { Text = "关闭", AutoSize = true };
        var btnCopy = new Button { Text = "复制详情", AutoSize = true };
        var btnOpen = new Button { Text = "打开日志目录", AutoSize = true };
        buttons.Controls.AddRange([btnClose, btnCopy, btnOpen]);

        Controls.Add(body);
        Controls.Add(buttons);
        Controls.SetChildIndex(body, 0);
        UiTheme.Apply(this);
        UiTheme.StylePrimary(btnClose);

        btnClose.Click += (_, _) => Close();
        btnCopy.Click += (_, _) => CopyDetail();
        btnOpen.Click += (_, _) => OpenLogDir();
        AcceptButton = btnClose;
        CancelButton = btnClose;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _titleFont.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>记录到日志（拿本次会话内编号）并展示四要素对话框。</summary>
    public static new void Show(IWin32Window? owner, ISyncLogger? log, string headline, Exception ex)
    {
        var code = log?.ErrorC(headline, ex) ?? "—";
        var reason = SyncExecutor.DescribeFailure(ex, includePath: true);
        var advice = SyncExecutor.DescribeAdvice(ex);
        var detail = BuildDetailText(code, headline, reason, advice, ex);
        using var dialog = new UiError(headline, reason, advice, code, detail);
        if (owner is null) dialog.ShowDialog();
        else dialog.ShowDialog(owner);
    }

    /// <summary>复制详情的完整文本（纯函数，测试锁定）：编号 + 标题 + 原因 + 建议 + 完整异常详情 + 环境信息。</summary>
    internal static string BuildDetailText(string code, string headline, string reason, string advice, Exception ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"编号：{code}");
        sb.AppendLine($"标题：{headline}");
        sb.AppendLine($"原因：{reason}");
        sb.AppendLine($"建议：{advice}");
        sb.AppendLine();
        sb.AppendLine(LogText.Detail(ex));
        sb.AppendLine();
        sb.AppendLine("环境信息：");
        sb.AppendLine($"版本：v{AppInfo.DisplayVersion}");
        sb.AppendLine($"系统：{RuntimeInformation.OSDescription}");
        sb.AppendLine($".NET：{Environment.Version}");
        sb.AppendLine($"数据根：{AppPaths.Root}");
        sb.AppendLine($"程序目录：{AppContext.BaseDirectory}");
        sb.Append($"命令行：{Environment.CommandLine}");
        return sb.ToString();
    }

    private void CopyDetail()
    {
        try
        {
            Clipboard.SetText(_detailText);
            MessageBox.Show(this, "已把错误详情（编号、原因、建议、异常堆栈与环境信息）复制到剪贴板。",
                "已复制", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch
        {
            MessageBox.Show(this, "剪贴板暂时被其他程序占用，复制失败；请稍后在日志目录中查看对应记录。",
                "复制失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void OpenLogDir()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            System.Diagnostics.Process.Start("explorer.exe", AppPaths.LogDir);
        }
        catch
        {
            // 打不开目录不影响对话框本身
        }
    }
}
