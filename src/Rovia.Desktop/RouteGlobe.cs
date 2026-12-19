using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rovia.Desktop;

/// <summary>Static vector illustration. The arcs are decorative and carry no location data.</summary>
public sealed class RouteGlobe : Control
{
    private static readonly Pen GridPen = new(Brush.Parse("#433D92DC"), 0.85);
    private static readonly Pen EdgePen = new(Brush.Parse("#895BB7EE"), 1.2);
    private static readonly IBrush Sea = Brush.Parse("#65133765");
    private static readonly IBrush Land = Brush.Parse("#886BBDFF");
    private static readonly IBrush Cyan = Brush.Parse("#72EEFF");
    private static readonly IBrush Violet = Brush.Parse("#B0A0FF");

    // Precompute once for every window. No timer, network access or redraw on status updates.
    private static readonly Geometry[] Graticules = BuildGrid();
    private static readonly Point[] Dots = BuildDots();
    private static readonly Geometry North = Geometry.Parse("M 32,153 C 57,60 166,18 263,89 S 375,141 398,80");
    private static readonly Geometry South = Geometry.Parse("M 62,85 C 70,147 213,204 311,127 S 380,24 349,20");
    private static readonly Geometry Orbit = Geometry.Parse("M 48,97 C 4,151 86,193 257,154 C 332,137 378,95 367,67");

    private static Point Project(double lon, double lat)
    {
        double x = Math.Sin(lon) * Math.Cos(lat);
        double y = Math.Sin(lat);
        return new Point(209 + 127 * (x * .94 + y * .342), 135 + 127 * (x * .342 - y * .94));
    }

    private static Geometry[] BuildGrid()
    {
        List<Geometry> lines = [];
        for (int j = -5; j <= 5; j++)
        {
            double angle = j * Math.PI / 12;
            foreach (bool meridian in new[] { true, false })
            {
                StreamGeometry path = new();
                using (StreamGeometryContext line = path.Open())
                {
                    for (int k = -36; k <= 36; k++)
                    {
                        double t = k * Math.PI / 72;
                        Point p = meridian ? Project(angle, t) : Project(t, angle);
                        if (k == -36) line.BeginFigure(p, false);
                        else line.LineTo(p);
                    }
                    line.EndFigure(false);
                }
                lines.Add(path);
            }
        }
        return [.. lines];
    }

    private static Point[] BuildDots()
    {
        List<Point> dots = [];
        for (int y = -30; y < 30; y++)
        for (int x = -32; x <= 32; x++)
        {
            double lon = x * .045, lat = y * .045;
            double field = Math.Cos(5 * lon + Math.Sin(lat * 8)) + Math.Sin(6 * lat - 3 * lon)
                + .46 * Math.Sin(13 * lon + 10 * lat) + .18 * Math.Sin(x * 7 + y * 4);
            if (field > .34) dots.Add(Project(lon, lat));
        }
        return [.. dots];
    }

    public override void Render(DrawingContext context)
    {
        context.DrawEllipse(Sea, EdgePen, new Point(209, 135), 127, 127);
        foreach (Geometry line in Graticules) context.DrawGeometry(null, GridPen, line);
        foreach (Point dot in Dots) context.DrawEllipse(Land, null, dot, 1.15, 1.15);
        context.DrawGeometry(null, EdgePen, Orbit);
        context.DrawGeometry(null, new Pen(Violet, 1.5), South);
        context.DrawGeometry(null, new Pen(Cyan, 1.8), North);
        Beacon(new Point(263, 89), Cyan);
        Beacon(new Point(311, 127), Violet);
        Beacon(new Point(32, 153), Cyan);
        Beacon(new Point(62, 85), Violet);

        void Beacon(Point point, IBrush brush)
        {
            using (context.PushOpacity(.14)) context.DrawEllipse(brush, null, point, 13, 13);
            context.DrawEllipse(brush, new Pen(Brushes.White, 1.2), point, 4, 4);
        }
    }
}
