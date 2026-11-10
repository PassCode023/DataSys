namespace DataSys.App.Resources;

public enum TrayState { Ok, Syncing, Error }

/// <summary>运行时绘制的托盘/窗体图标（绿/黄/红圆点），免去二进制图标资源。</summary>
public static class TrayIcons
{
    private static readonly Dictionary<TrayState, Icon> Cache = [];

    public static Icon AppIcon(TrayState state)
    {
        if (Cache.TryGetValue(state, out var cached)) return cached;
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            var color = state switch
            {
                TrayState.Ok => Color.SeaGreen,
                TrayState.Syncing => Color.Goldenrod,
                TrayState.Error => Color.Firebrick,
                _ => Color.Gray,
            };
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, 2, 2, 12, 12);
        }
        var icon = Icon.FromHandle(bmp.GetHicon());
        Cache[state] = icon;
        return icon;
    }
}
