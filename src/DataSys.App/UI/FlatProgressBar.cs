using System.ComponentModel;
using System.Windows.Forms;

namespace DataSys.App.UI;

/// <summary>
/// v2.1 B3：扁平自绘进度条（8px，主题绿填充）。三态：
/// 确定进度（Value/Maximum，long）、不确定流动动画（Indeterminate，扫描/比对阶段）、空闲保留上轮值。
/// 动画帧号独立于真实时钟（<see cref="AnimationFrame"/>），测试可注入以获得确定性。
/// </summary>
public sealed class FlatProgressBar : Control
{
    internal const int AnimationPeriod = 40;   // 帧：一个完整流动周期

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 60 };
    private long _value;
    private long _maximum;
    private bool _indeterminate;
    private long _frame;

    public FlatProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 8;
        TabStop = false;
        _timer.Tick += (_, _) =>
        {
            _frame++;
            Invalidate();
        };
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public long Maximum
    {
        get => _maximum;
        set
        {
            _maximum = Math.Max(0, value);
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public long Value
    {
        get => _value;
        set
        {
            _value = Math.Max(0, value);
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Indeterminate
    {
        get => _indeterminate;
        set
        {
            if (_indeterminate == value) return;
            _indeterminate = value;
            if (value && Visible) _timer.Start();
            else _timer.Stop();
            Invalidate();
        }
    }

    /// <summary>测试/门禁注入动画帧（真实运行时由内部计时器递增）。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal long AnimationFrame
    {
        get => _frame;
        set
        {
            _frame = value;
            Invalidate();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && _indeterminate) _timer.Start();
        else _timer.Stop();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>计算填充矩形（纯函数，测试锁定三种状态）：确定进度按比例；不确定按帧号在轨道内流动；
    /// 无进度返回空矩形。</summary>
    internal static RectangleF FillRectangle(RectangleF track, long value, long maximum, bool indeterminate, long frame)
    {
        if (track.Width <= 0 || track.Height <= 0) return RectangleF.Empty;
        if (indeterminate)
        {
            var segWidth = Math.Max(3f, track.Width / 4f);
            var span = track.Width + segWidth;
            var phase = (int)(((frame % AnimationPeriod) + AnimationPeriod) % AnimationPeriod) / (float)AnimationPeriod;
            var x = track.Left - segWidth + span * phase;
            var left = Math.Max(track.Left, x);
            var right = Math.Min(track.Right, x + segWidth);
            return right > left ? new RectangleF(left, track.Top, right - left, track.Height) : RectangleF.Empty;
        }
        if (maximum <= 0 || value <= 0) return RectangleF.Empty;
        var ratio = Math.Min(1.0, value / (double)maximum);
        return new RectangleF(track.Left, track.Top, (float)(track.Width * ratio), track.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var track = new RectangleF(0, 0, Width, Height);
        using (var trackBrush = new SolidBrush(UiTheme.Separator))
            e.Graphics.FillRectangle(trackBrush, track);
        var fill = FillRectangle(track, _value, _maximum, _indeterminate, _frame);
        if (fill.Width > 0)
        {
            using var fillBrush = new SolidBrush(UiTheme.Accent);
            e.Graphics.FillRectangle(fillBrush, fill);
        }
    }
}
