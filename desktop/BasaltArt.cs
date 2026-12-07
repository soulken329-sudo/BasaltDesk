using System.Windows;
using System.Windows.Media;

namespace BasaltDesk;

// An isometric study of columnar basalt. Drawn once at the display's own resolution.
public sealed class BasaltArt : FrameworkElement
{
    private static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b;
    }
    private static Pen Stroke(string hex, double width = 1) { var p = new Pen(Brush(hex), width); p.Freeze(); return p; }
    private static StreamGeometry Polygon(params Point[] points)
    {
        var g = new StreamGeometry();
        using (var c = g.Open()) { c.BeginFigure(points[0], true, true); c.PolyLineTo(points[1..], true, false); }
        g.Freeze(); return g;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        dc.PushClip(new RectangleGeometry(new Rect(RenderSize)));
        double scale = Math.Min(ActualWidth / 410, ActualHeight / 210);
        dc.PushTransform(new TranslateTransform((ActualWidth - 410 * scale) / 2, (ActualHeight - 210 * scale) / 2));
        dc.PushTransform(new ScaleTransform(scale, scale));
        var dot = Brush("#4A443A");
        for (int x = 12; x < 410; x += 18)
            for (int y = 10; y < 210; y += 18) dc.DrawEllipse(dot, null, new Point(x, y), .7, .7);
        var grid = Stroke("#36322E", .7);
        for (int i = -3; i < 6; i++)
        {
            dc.DrawLine(grid, new Point(12 + i * 46, 158), new Point(162 + i * 46, 228));
            dc.DrawLine(grid, new Point(90 + i * 46, 228), new Point(237 + i * 46, 158));
        }
        // Back to front, so the planes and joints of neighbouring columns overlap correctly.
        Pillar(dc, 150, 150, 61, 28, 0);
        Pillar(dc, 203, 150, 107, 32, 1);
        Pillar(dc, 253, 150, 76, 28, 2);
        Pillar(dc, 298, 158, 51, 24, 0);
        Pillar(dc, 120, 169, 32, 24, 2);
        Pillar(dc, 173, 169, 74, 31, 2);
        Pillar(dc, 228, 172, 137, 32, 0);
        Pillar(dc, 277, 175, 64, 27, 1);
        Pillar(dc, 148, 188, 39, 25, 0);
        Pillar(dc, 200, 192, 66, 30, 1);
        Pillar(dc, 250, 192, 42, 26, 2);
        dc.Pop(); dc.Pop(); dc.Pop();
    }

    private static void Pillar(DrawingContext dc, double x, double y, double h, double r, int variety)
    {
        Point[] top = [new(x-r,y-h-2),new(x-r*.53,y-h-r*.40),new(x+r*.43,y-h-r*.46),
            new(x+r,y-h-1),new(x+r*.52,y-h+r*.38),new(x-r*.47,y-h+r*.44)];
        var colors = new[] { "#665342", "#4D4034", "#544839" };
        var edge = Stroke("#927253", .9);
        for (int i = 3; i <= 5; i++)
        {
            var a = top[i]; var b = top[(i + 1) % 6];
            var downA = new Point(a.X, a.Y + h); var downB = new Point(b.X, b.Y + h);
            var face = i switch { 3 => "#272626", 4 => colors[variety], _ => "#39332F" };
            var gradient = new LinearGradientBrush(Brush(face).Color, Brush("#262525").Color, 83);
            gradient.Freeze();
            dc.DrawGeometry(gradient, Stroke("#51463C", .8), Polygon(a, b, downB, downA));
            double[] cuts = [.12,.19,.43,.48,.72,.89];
            foreach (double f in cuts)
            {
                var start = new Point(a.X, a.Y+h*f);
                var end = new Point(b.X, b.Y+h*f+(i%2==0?1.1:-1.1));
                dc.DrawLine(Stroke(i == 4 ? "#705944" : "#45403A", .55), start, end);
            }
            dc.DrawLine(edge, a, b);
        }
        dc.DrawGeometry(Brush(new[] {"#9D7E5F","#746758","#8A7159"}[variety]), Stroke("#C39B70", .9), Polygon(top));
        dc.DrawLine(Stroke("#B59673", .6), top[1], new Point(x+r*.12,y-h+1));
        dc.DrawLine(Stroke("#B59673", .6), new Point(x+r*.12,y-h+1), top[4]);
    }
}
