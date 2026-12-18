namespace DataSys.Tests;

/// <summary>让测试里的窗体到达设计尺寸（默认/最小尺寸）。Windows 默认把窗口大小限制在屏幕的最大跟踪尺寸内：
/// 显示器休眠、远程会话断开时系统可能回落到 640×480，窗体被压到设计尺寸以下，凡是依赖窗体真实尺寸的断言
///（列宽放得下、还原条不折行、150% 缩放后不重叠）都会跟着失败——2026-12-18 打包前实测 6 项界面测试与
/// 布局门禁同时变红。放开最大尺寸只解除这一项限制，不参与布局；必须在窗体显示（建句柄）之前调用。
/// 布局门禁（DataSys.App 的 --verify-layout）对被测窗体做同样的处理，并把当前屏幕尺寸写进报告。</summary>
internal static class DesignSize
{
    private static readonly System.Drawing.Size Lifted = new(5000, 5000);

    public static T Form<T>(T form) where T : System.Windows.Forms.Form
    {
        form.MaximumSize = Lifted;
        return form;
    }
}
