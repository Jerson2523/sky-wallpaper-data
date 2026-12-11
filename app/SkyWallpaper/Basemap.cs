using System.IO.Compression;
using SkiaSharp;

namespace SkyWallpaper;

/// <summary>Offline map outlines (Natural Earth, public domain) bundled into the exe.</summary>
internal sealed class Basemap
{
    public sealed class Line
    {
        public byte Cls;
        public float[] Pts; // lon,lat pairs
        public float MinLon, MinLat, MaxLon, MaxLat;
    }
    public sealed class Place { public float Lon, Lat; public byte Rank; public int Pop; public string Name; }

    public const int Coast = 0, Lakes = 1, Borders = 2, States = 3, Roads = 4, Land = 5;
    public readonly Dictionary<int, List<Line>> Layers = new();
    public readonly List<Place> Places = new();

    public static Basemap LoadEmbedded()
    {
        var bm = new Basemap();
        var asm = typeof(Basemap).Assembly;
        var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("basemap.bin.gz", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Map data missing from exe. Resources: " + string.Join(", ", asm.GetManifestResourceNames()));
        using var s = asm.GetManifestResourceStream(resName);
        using var gz = new GZipStream(s, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        ms.Position = 0;
        using var r = new BinaryReader(ms);
        r.ReadBytes(8); // magic
        int layerCount = r.ReadInt32();
        for (int li = 0; li < layerCount; li++)
        {
            int id = r.ReadByte();
            int n = r.ReadInt32();
            var list = new List<Line>(n);
            for (int i = 0; i < n; i++)
            {
                var line = new Line { Cls = r.ReadByte() };
                int count = r.ReadInt32();
                line.Pts = new float[count * 2];
                float minX = 999, minY = 999, maxX = -999, maxY = -999;
                for (int k = 0; k < count; k++)
                {
                    float x = r.ReadInt32() / 1e5f, y = r.ReadInt32() / 1e5f;
                    line.Pts[k * 2] = x; line.Pts[k * 2 + 1] = y;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
                line.MinLon = minX; line.MinLat = minY; line.MaxLon = maxX; line.MaxLat = maxY;
                list.Add(line);
            }
            bm.Layers[id] = list;
        }
        int pc = r.ReadInt32();
        for (int i = 0; i < pc; i++)
        {
            var p = new Place { Lon = r.ReadInt32() / 1e5f, Lat = r.ReadInt32() / 1e5f, Rank = r.ReadByte(), Pop = r.ReadInt32() };
            int len = r.ReadByte();
            p.Name = System.Text.Encoding.UTF8.GetString(r.ReadBytes(len));
            bm.Places.Add(p);
        }
        bm.Places.Sort((a, b) => b.Pop.CompareTo(a.Pop));
        return bm;
    }

    /// <summary>Draws the map for the given view into a canvas (called rarely; the result is cached).</summary>
    public void Render(SKCanvas c, View v, Palette pal, float ui, bool labels)
    {
        c.Clear(pal.Water);
        var (minLat, maxLat, minLon, maxLon) = v.Bounds();
        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeJoin = SKStrokeJoin.Round, StrokeCap = SKStrokeCap.Round };

        fill.Color = pal.Land;
        DrawLayer(c, Land, v, minLat, maxLat, minLon, maxLon, fill, closed: true, cls: -1);
        fill.Color = pal.Water;
        DrawLayer(c, Lakes, v, minLat, maxLat, minLon, maxLon, fill, closed: true, cls: -1);

        stroke.Color = pal.Coast; stroke.StrokeWidth = 1.1f * ui;
        DrawLayer(c, Coast, v, minLat, maxLat, minLon, maxLon, stroke, false, -1);
        DrawLayer(c, Lakes, v, minLat, maxLat, minLon, maxLon, stroke, true, -1);

        if (v.RadiusKm < 700)
        {
            if (v.RadiusKm < 260) { stroke.Color = pal.RoadMinor; stroke.StrokeWidth = 0.9f * ui; DrawLayer(c, Roads, v, minLat, maxLat, minLon, maxLon, stroke, false, 0); }
            stroke.Color = pal.RoadMajor; stroke.StrokeWidth = (v.RadiusKm < 260 ? 1.8f : 1.1f) * ui;
            DrawLayer(c, Roads, v, minLat, maxLat, minLon, maxLon, stroke, false, 1);
        }
        if (v.RadiusKm < 2500)
        {
            stroke.Color = pal.States; stroke.StrokeWidth = 1f * ui;
            stroke.PathEffect = SKPathEffect.CreateDash(new[] { 6f * ui, 4f * ui }, 0);
            DrawLayer(c, States, v, minLat, maxLat, minLon, maxLon, stroke, false, -1);
            stroke.PathEffect = null;
        }
        stroke.Color = pal.Borders; stroke.StrokeWidth = 1.6f * ui;
        DrawLayer(c, Borders, v, minLat, maxLat, minLon, maxLon, stroke, false, -1);

        DrawPlaces(c, v, pal, ui, labels, minLat, maxLat, minLon, maxLon);
    }

    private void DrawLayer(SKCanvas c, int id, View v, double minLat, double maxLat, double minLon, double maxLon,
                           SKPaint paint, bool closed, int cls)
    {
        if (!Layers.TryGetValue(id, out var lines)) return;
        using var path = new SKPath();
        foreach (var l in lines)
        {
            if (cls >= 0 && l.Cls != cls) continue;
            if (l.MaxLat < minLat || l.MinLat > maxLat) continue;
            if (!v.LonOverlaps(l.MinLon, l.MaxLon, minLon, maxLon)) continue;
            var pts = l.Pts;
            var p0 = v.Project(pts[1], pts[0]);
            path.MoveTo(p0);
            float lx = p0.X, ly = p0.Y;
            for (int i = 2; i < pts.Length; i += 2)
            {
                var p = v.Project(pts[i + 1], pts[i]);
                if (Math.Abs(p.X - lx) + Math.Abs(p.Y - ly) < 0.6f && i < pts.Length - 2) continue; // sub-pixel skip
                path.LineTo(p); lx = p.X; ly = p.Y;
            }
            if (closed) path.Close();
        }
        c.DrawPath(path, paint);
    }

    private void DrawPlaces(SKCanvas c, View v, Palette pal, float ui, bool labels, double minLat, double maxLat, double minLon, double maxLon)
    {
        int maxRank = v.RadiusKm < 120 ? 10 : v.RadiusKm < 300 ? 8 : v.RadiusKm < 800 ? 6 : v.RadiusKm < 2000 ? 4 : 2;
        using var glow = new SKPaint { IsAntialias = true };
        using var dot = new SKPaint { IsAntialias = true, Color = pal.PlaceDot };
        using var text = new SKPaint { IsAntialias = true, Color = pal.Label, TextSize = 12f * ui, Typeface = SKTypeface.FromFamilyName("Segoe UI") };
        using var halo = new SKPaint { IsAntialias = true, Color = pal.LabelHalo, TextSize = 12f * ui, Typeface = text.Typeface, Style = SKPaintStyle.Stroke, StrokeWidth = 3f * ui };
        var taken = new List<SKRect>();
        int shown = 0;
        foreach (var p in Places)
        {
            if (p.Lat < minLat || p.Lat > maxLat || !v.LonOverlaps(p.Lon, p.Lon, minLon, maxLon)) continue;
            var s = v.Project(p.Lat, p.Lon);
            // City lights at night, scaled by population.
            if (pal.Night > 0.05f)
            {
                float r = (float)(Math.Clamp(Math.Log10(Math.Max(p.Pop, 1000)) - 3, 0.3, 4) * 7 * ui * Math.Min(2.5, 300 / Math.Max(v.RadiusKm, 60)));
                glow.Shader = SKShader.CreateRadialGradient(s, r, new[] { pal.CityGlow.WithAlpha((byte)(170 * pal.Night)), SKColors.Transparent }, null, SKShaderTileMode.Clamp);
                c.DrawCircle(s, r, glow);
                glow.Shader = null;
            }
            if (p.Rank > maxRank || shown > 45) continue;
            float w = text.MeasureText(p.Name);
            var box = new SKRect(s.X + 5 * ui, s.Y - 13 * ui, s.X + 7 * ui + w, s.Y + 4 * ui);
            if (taken.Any(t => t.IntersectsWith(box))) continue;
            taken.Add(box);
            shown++;
            c.DrawCircle(s, 2.4f * ui, dot);
            if (labels)
            {
                c.DrawText(p.Name, s.X + 6 * ui, s.Y, halo);
                c.DrawText(p.Name, s.X + 6 * ui, s.Y, text);
            }
        }
    }
}

/// <summary>Top-down map view centred on the user.</summary>
internal readonly struct View
{
    public readonly double Lat0, Lon0, RadiusKm, CosLat0, PxPerKm;
    public readonly float Cx, Cy, Width, Height;

    public View(double lat0, double lon0, double radiusKm, float cx, float cy, float width, float height, float primaryMinSide)
    {
        Lat0 = lat0; Lon0 = lon0; RadiusKm = radiusKm; Cx = cx; Cy = cy; Width = width; Height = height;
        CosLat0 = Math.Max(0.05, Math.Cos(lat0 * Geo.Deg));
        PxPerKm = primaryMinSide / 2.0 / radiusKm;
    }

    public SKPoint Project(double lat, double lon)
    {
        double dx = Geo.WrapLon(lon - Lon0) * CosLat0 * 111.32;
        double dy = (lat - Lat0) * 110.574;
        return new SKPoint((float)(Cx + dx * PxPerKm), (float)(Cy - dy * PxPerKm));
    }

    /// <summary>Lat/lon box covering the whole window (all monitors).</summary>
    public (double minLat, double maxLat, double minLon, double maxLon) Bounds()
    {
        double halfWkm = Math.Max(Cx, Width - Cx) / PxPerKm, halfHkm = Math.Max(Cy, Height - Cy) / PxPerKm;
        double dLat = halfHkm / 110.574 + 0.2, dLon = Math.Min(180, halfWkm / (111.32 * CosLat0) + 0.2);
        return (Lat0 - dLat, Lat0 + dLat, Lon0 - dLon, Lon0 + dLon);
    }

    public double ExtentKm => Math.Sqrt(Math.Pow(Math.Max(Cx, Width - Cx), 2) + Math.Pow(Math.Max(Cy, Height - Cy), 2)) / PxPerKm;

    public bool LonOverlaps(double aMin, double aMax, double minLon, double maxLon)
    {
        if (maxLon - minLon >= 359) return true;
        for (int k = -1; k <= 1; k++)
            if (aMax + 360 * k >= minLon && aMin + 360 * k <= maxLon) return true;
        return false;
    }
}
