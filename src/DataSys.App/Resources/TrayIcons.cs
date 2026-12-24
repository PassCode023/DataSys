using System.Drawing.Drawing2D;

namespace DataSys.App.Resources;

public enum TrayState { Ok, Syncing, Error }

/// <summary>
/// 应用/托盘图标（与程序图标同款设计：浅蓝圆角底 + 蓝色双向箭头）。
/// v2.2.0：主题改用白蓝配色——Ok=浅蓝底；Error=浅红底；
/// Syncing 两帧交替（箭头实/虚）实现托盘闪烁。
/// </summary>
public static class TrayIcons
{
    private const int Size = 16;
    private static readonly object Gate = new();
    private static readonly Dictionary<(TrayState, int Frame), Icon> Cache = [];
    private static Icon? _appIcon;

    /// <summary>托盘/窗体用静态图标（Ok/Error 语义色）。</summary>
    public static Icon AppIcon(TrayState state) => Frame(state, frame: 0);

    /// <summary>同步中闪烁帧：frame 0/1 交替。</summary>
    public static Icon SyncingFrame(int frame) => Frame(TrayState.Syncing, frame & 1);

    /// <summary>嵌入的 app-icon.ico（32px），用于窗体标题栏与任务栏，与 exe 图标一致。</summary>
    public static Icon WindowIcon()
    {
        lock (Gate)
        {
            if (_appIcon is not null) return _appIcon;
            var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream("DataSys.App.Resources.app-icon.ico")
                         ?? throw new InvalidOperationException("缺少嵌入图标资源");
            _appIcon = new Icon(stream, 32, 32);
            return _appIcon;
        }
    }

    private static Icon Frame(TrayState state, int frame)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue((state, frame), out var cached)) return cached;
            using var bmp = Draw(state, frame);
            var icon = Icon.FromHandle(bmp.GetHicon());
            Cache[(state, frame)] = icon;
            return icon;
        }
    }

    private static Bitmap Draw(TrayState state, int frame)
    {
        var bmp = new Bitmap(Size, Size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var s = Size / 256f;

        var bg = state switch
        {
            TrayState.Ok => Color.FromArgb(230, 244, 255),      // 浅蓝 #E6F4FF（同应用图标）
            TrayState.Syncing => Color.FromArgb(210, 232, 255), // 同步中：略深的浅蓝 #D2E8FF
            TrayState.Error => Color.FromArgb(250, 227, 227),   // 错误：浅红底
            _ => Color.FromArgb(230, 244, 255),
        };

        // 圆角底（16px 下半径约 2.75）
        using (var bgBrush = new SolidBrush(bg))
        using (var path = RoundedRect(new RectangleF(0, 0, Size, Size), BaseRadius * s))
            g.FillPath(bgBrush, path);

        // 箭头：主题强调蓝 #1677FF；同步中第二帧用半透明箭头 → 闪烁
        var alpha = state == TrayState.Syncing && frame == 1 ? 80 : 255;
        var arrow = Color.FromArgb(alpha, 0x16, 0x77, 0xFF);
        FillArrow(g, arrow, up: true, cx: 82f, tipY: 62f, tailY: 198f, headW: 84f, headH: 62f, shaftW: 34f, s);
        FillArrow(g, arrow, up: false, cx: 174f, tipY: 194f, tailY: 58f, headW: 84f, headH: 62f, shaftW: 34f, s);
        return bmp;
    }

    private static float BaseRadius => 44f;

    private static void FillArrow(Graphics g, Color color, bool up, float cx, float tipY, float tailY,
        float headW, float headH, float shaftW, float s)
    {
        var tip = tipY * s;
        var tail = tailY * s;
        headW *= s; headH *= s; shaftW *= s;
        var dir = Math.Sign(tail - tip);
        var headBase = tip + dir * headH;

        var pts = new PointF[]
        {
            new(cx * s, tip),
            new(cx * s + headW / 2, headBase),
            new(cx * s + shaftW / 2, headBase),
            new(cx * s + shaftW / 2, tail),
            new(cx * s - shaftW / 2, tail),
            new(cx * s - shaftW / 2, headBase),
            new(cx * s - headW / 2, headBase),
        };
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, pts);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
