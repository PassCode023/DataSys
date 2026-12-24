using DataSys.App.Gate;
using DataSys.App.UI;

namespace DataSys.Tests;

/// <summary>
/// v2.1 B2：UiTheme 主题层——色板常量、Apply 对各控件类的扁平化属性、
/// 主按钮强调色、七个窗体构造函数都显式应用主题字体（门禁/测试直接 new 窗体也生效）。
/// </summary>
[Collection("ui-serial")]
public class UiThemeV21Tests
{
    private static int Rgb(Color c) => c.ToArgb() & 0xFFFFFF;

    [Fact]
    public void 色板常量锁定()
    {
        // v2.2.0：前端配色由白绿改为白蓝（强调色蓝 #1677FF、悬停深蓝 #0958D9、选中浅蓝底 #E6F4FF）
        Assert.Equal(0x1677FF, Rgb(UiTheme.Accent));
        Assert.Equal(0x0958D9, Rgb(UiTheme.AccentHover));
        Assert.Equal(0xF7F7F7, Rgb(UiTheme.WindowBg));
        Assert.Equal(0xFFFFFF, Rgb(UiTheme.Surface));
        Assert.Equal(0xEDEDED, Rgb(UiTheme.Separator));
        Assert.Equal(0x191919, Rgb(UiTheme.TextPrimary));
        Assert.Equal(0x888888, Rgb(UiTheme.TextSecondary));
        Assert.Equal(0xFA5151, Rgb(UiTheme.Error));
        Assert.Equal(0xFA9D3B, Rgb(UiTheme.Warning));
        Assert.Equal(0xE6F4FF, Rgb(UiTheme.SelectionBg));
        Assert.Equal(0xDCDCDC, Rgb(UiTheme.ButtonBorder));
        Assert.Equal(0xF2F2F2, Rgb(UiTheme.ButtonHover));
        Assert.Equal("Microsoft YaHei UI", UiTheme.UiFont.Name);
        Assert.Equal(9F, UiTheme.UiFont.Size);
        Assert.Equal("Consolas", UiTheme.MonoFont.Name);
    }

    [Fact]
    public void Apply_统一窗口底色字体与各控件扁平属性()
    {
        LayoutGateTests.StaRun(() =>
        {
            using var form = new Form();
            var button = new Button { Text = "按钮" };
            var primary = new Button { Text = "确定" };
            var label = new Label { Text = "标签", ForeColor = UiTheme.TextSecondary };
            var textBox = new TextBox();
            var combo = new ComboBox();
            var list = new ListBox();
            var listView = new ListView();
            var grid = new DataGridView();
            var page = new TabPage("页签");
            var tabs = new TabControl();
            tabs.TabPages.Add(page);
            var status = new StatusStrip();
            status.Items.Add(new ToolStripStatusLabel("就绪"));
            form.Controls.AddRange([button, primary, label, textBox, combo, list, listView, grid, tabs, status]);

            UiTheme.Apply(form);
            UiTheme.StylePrimary(primary);

            Assert.Same(UiTheme.UiFont, form.Font);
            Assert.Equal(UiTheme.WindowBg, form.BackColor);
            Assert.Equal(UiTheme.TextPrimary, form.ForeColor);

            Assert.Equal(FlatStyle.Flat, button.FlatStyle);
            Assert.Equal(UiTheme.Surface, button.BackColor);
            Assert.Equal(UiTheme.ButtonBorder, button.FlatAppearance.BorderColor);
            Assert.Equal(UiTheme.ButtonHover, button.FlatAppearance.MouseOverBackColor);

            Assert.Equal(UiTheme.Accent, primary.BackColor);
            Assert.Equal(Color.White, primary.ForeColor);
            Assert.Equal(0, primary.FlatAppearance.BorderSize);
            Assert.Equal(UiTheme.AccentHover, primary.FlatAppearance.MouseOverBackColor);

            Assert.Equal(Color.Transparent, label.BackColor);
            Assert.Equal(UiTheme.TextSecondary, label.ForeColor);   // 显式语义色保留
            Assert.Equal(BorderStyle.FixedSingle, textBox.BorderStyle);
            Assert.Equal(UiTheme.Surface, textBox.BackColor);
            Assert.Equal(FlatStyle.Flat, combo.FlatStyle);
            Assert.Equal(UiTheme.Surface, list.BackColor);
            Assert.Equal(UiTheme.Surface, listView.BackColor);
            Assert.False(grid.EnableHeadersVisualStyles);
            Assert.Equal(UiTheme.Surface, grid.BackgroundColor);
            Assert.Equal(UiTheme.Separator, grid.GridColor);
            Assert.Equal(UiTheme.SelectionBg, grid.DefaultCellStyle.SelectionBackColor);
            Assert.Equal(UiTheme.Surface, page.BackColor);
            Assert.Equal(UiTheme.Surface, status.BackColor);
            Assert.Equal(UiTheme.TextSecondary, ((ToolStripStatusLabel)status.Items[0]).ForeColor);
        });
    }

    [Fact]
    public void 八个交付窗体构造函数都显式应用主题字体()
    {
        LayoutGateTests.StaRun(() =>
        {
            foreach (Form form in new Form[]
                     {
                         DesignSize.Form(new MainForm()),
                         DesignSize.Form(new TaskEditDialog()),
                         new LogForm(),
                         new FolderPickDialog(),
                         new YearRangeDialog(),
                         DesignSize.Form(new SyncResultForm()),
                         DesignSize.Form(new HistoryForm()),
                         DesignSize.Form(new UiError("示例错误", "原因", "建议", "E-0001", "详情")),
                     })
            {
                using (form)
                {
                    Assert.Same(UiTheme.UiFont, form.Font);
                    Assert.Equal(UiTheme.WindowBg, form.BackColor);
                }
            }
        });
    }
}
