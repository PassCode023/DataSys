using System.Drawing.Drawing2D;

// ============================================================
// DataSys 应用图标生成器：浅蓝色圆角底 + 蓝色双向箭头（v2.2.0 白蓝配色）
// 输出：app-icon.ico（256/48/32/16 多尺寸 PNG 条目）+ 各尺寸预览 PNG
// 用法：dotnet run -- <输出目录>
// ============================================================

var outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);

const int Master = 256;
const int BaseRadius = 44;          // 256 画布下的圆角半径
static Color Bg() => Color.FromArgb(230, 244, 255);               // 浅蓝 #E6F4FF
static Color ArrowColor() => Color.FromArgb(22, 119, 255);        // 强调蓝 #1677FF

using var master = DrawAt(Master);
master.Save(Path.Combine(outDir, "icon-256.png"), System.Drawing.Imaging.ImageFormat.Png);

foreach (var size in new[] { 48, 32, 16 })
{
    using var scaled = new Bitmap(size, size);
    using (var g = Graphics.FromImage(scaled))
    {
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(master, new Rectangle(0, 0, size, size));
    }
    scaled.Save(Path.Combine(outDir, $"icon-{size}.png"), System.Drawing.Imaging.ImageFormat.Png);
}

PackIco(
    Path.Combine(outDir, "app-icon.ico"),
    new[] { (256, "icon-256.png"), (48, "icon-48.png"), (32, "icon-32.png"), (16, "icon-16.png") },
    outDir);
Console.WriteLine("icon written: " + Path.Combine(outDir, "app-icon.ico"));
return 0;

static Bitmap DrawAt(int size)
{
    var bmp = new Bitmap(size, size);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    float s = size / 256f;
    float radius = BaseRadius * s;

    // 圆角底
    using var bgBrush = new SolidBrush(Bg());
    using var path = RoundedRect(new RectangleF(0, 0, size, size), radius);
    g.FillPath(bgBrush, path);

    // 左（上箭头）/ 右（下箭头），几何按 256 画布定义后缩放
    var arrow = Scale(s);
    FillArrow(g, ArrowColor(), up: true,  cx: 82f,  tipY: 62f,  tailY: 198f, headW: 84f, headH: 62f, shaftW: 34f, scale: s);
    FillArrow(g, ArrowColor(), up: false, cx: 174f, tipY: 194f, tailY: 58f,  headW: 84f, headH: 62f, shaftW: 34f, scale: s);
    return bmp;
}

static Func<float, float> Scale(float s) => v => v * s;

static void FillArrow(Graphics g, Color color, bool up, float cx, float tipY, float tailY,
    float headW, float headH, float shaftW, float scale)
{
    // 垂直箭头多边形：tipY=尖端 y，tailY=杆尾 y（上下两种朝向统一由 dir 推导）
    var tip = tipY * scale;
    var tail = tailY * scale;
    headW *= scale; headH *= scale; shaftW *= scale;
    var dir = Math.Sign(tail - tip);
    var headBase = tip + dir * headH;

    var pts = new PointF[]
    {
        new(cx * scale, tip),                          // 尖
        new(cx * scale + headW / 2, headBase),         // 头右底
        new(cx * scale + shaftW / 2, headBase),        // 杆右上
        new(cx * scale + shaftW / 2, tail),            // 杆尾右
        new(cx * scale - shaftW / 2, tail),            // 杆尾左
        new(cx * scale - shaftW / 2, headBase),        // 杆左上
        new(cx * scale - headW / 2, headBase),         // 头左底
    };
    using var brush = new SolidBrush(color);
    g.FillPolygon(brush, pts);
}

static GraphicsPath RoundedRect(RectangleF r, float radius)
{
    var p = new GraphicsPath();
    float d = radius * 2;
    p.AddArc(r.X, r.Y, d, d, 180, 90);
    p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
    p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    p.CloseFigure();
    return p;
}

static void PackIco(string icoPath, (int Size, string File)[] entries, string dir)
{
    var datas = entries
        .Select(e => File.ReadAllBytes(Path.Combine(dir, e.File)))
        .ToList();

    using var fs = new FileStream(icoPath, FileMode.Create);
    using var w = new BinaryWriter(fs);
    w.Write((short)0);              // reserved
    w.Write((short)1);              // type: icon
    w.Write((short)entries.Length);
    var offset = 6 + 16 * entries.Length;
    for (var i = 0; i < entries.Length; i++)
    {
        var size = entries[i].Size;
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0);           // colors
        w.Write((byte)0);           // reserved
        w.Write((short)1);          // planes
        w.Write((short)32);         // bpp
        w.Write(datas[i].Length);
        w.Write(offset);
        offset += datas[i].Length;
    }
    foreach (var data in datas)
        w.Write(data);
}
