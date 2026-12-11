using SkiaSharp;

namespace SkyWallpaper;

/// <summary>Draws one frame: cached basemap, clouds, stars, satellites, planes, info card and status.</summary>
internal sealed class Scene : IDisposable
{
    private readonly Basemap _map;
    private readonly Settings _s;
    private readonly FlightService _flights;
    private readonly SatelliteService _sats;
    private readonly LocationService _loc;
    private readonly Input _input;

    private SKImage _baseCache;
    private View _cacheView;
    private float _cacheNight = -1;
    private DateTime _lastZoomInput = DateTime.MinValue;
    private SKImage _cloudTex;
    private float _cloudX, _cloudY;
    private readonly (float x, float y, float r, float phase)[] _stars;
    private readonly SKPath _planePath = MakePlanePath();
    private readonly SKTypeface _font = SKTypeface.FromFamilyName("Segoe UI");
    private readonly SKTypeface _fontBold = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);
    private readonly DateTime _started = DateTime.UtcNow;
    private string _pinned; // "p:<hex>" or "s:<norad>"
    private double _radius;
    public View? CurrentView { get; private set; }
    public float? NightOverride; // used by the headless self-test

    private sealed class Hit { public string Key; public SKPoint P; public Aircraft Plane; public SatState Sat; }
    private readonly List<Hit> _hits = new();

    public Scene(Basemap map, Settings s, FlightService f, SatelliteService sat, LocationService loc, Input input)
    {
        _map = map; _s = s; _flights = f; _sats = sat; _loc = loc; _input = input;
        _radius = s.ViewRadiusKm;
        var rnd = new Random(7);
        _stars = Enumerable.Range(0, 420).Select(_ => ((float)rnd.NextDouble(), (float)rnd.NextDouble(), (float)(0.4 + rnd.NextDouble() * rnd.NextDouble() * 1.6), (float)(rnd.NextDouble() * 6.28))).ToArray();
        _cloudTex = MakeCloudTexture(512);
    }

    public void Render(SKCanvas c, GRContext gr, int w, int h, Rectangle primary, Rectangle work, float ui, DateTime now, float dt)
    {
        // ---- input: zoom with the mouse wheel over the desktop ----
        int wheel = _input.TakeWheel();
        if (wheel != 0)
        {
            _s.ViewRadiusKm = Math.Clamp(_s.ViewRadiusKm * Math.Pow(0.85, wheel / 120.0), 15, 4000);
            _lastZoomInput = now;
        }
        _radius += (_s.ViewRadiusKm - _radius) * (1 - Math.Exp(-dt * 10)); // smooth zoom
        if (Math.Abs(_radius - _s.ViewRadiusKm) < _s.ViewRadiusKm * 0.002) _radius = _s.ViewRadiusKm;

        var (lat0, lon0) = _s.Location;
        float cx = primary.Left + primary.Width / 2f, cy = primary.Top + primary.Height / 2f;
        var view = new View(lat0, lon0, _radius, cx, cy, w, h, Math.Min(primary.Width, primary.Height));
        CurrentView = view;

        double sunEl = Geo.SunElevation(now, lat0, lon0);
        float night = NightOverride ?? Palette.NightFactor(sunEl);
        var pal = Palette.For(night);

        // ---- basemap: rendered rarely into a cached image, scaled during zoom ----
        bool zoomSettled = (now - _lastZoomInput).TotalMilliseconds > 250 && _radius == _s.ViewRadiusKm;
        bool needBase = _baseCache == null || _cacheView.Width != w || _cacheView.Height != h ||
                        Math.Abs(_cacheNight - night) > 0.03f || Math.Abs(_cacheView.Lat0 - lat0) > 0.001 || Math.Abs(_cacheView.Lon0 - lon0) > 0.001 ||
                        (zoomSettled && Math.Abs(_cacheView.RadiusKm - _radius) > 0.01) ||
                        (Math.Abs(_cacheView.RadiusKm / _radius - 1) > 1.5);
        if (needBase) RebuildBase(gr, view, pal, ui, w, h, night);

        float scale = (float)(view.PxPerKm / _cacheView.PxPerKm);
        if (Math.Abs(scale - 1) < 0.0005f) c.DrawImage(_baseCache, 0, 0);
        else
        {
            c.Save();
            c.Translate(cx, cy); c.Scale(scale); c.Translate(-cx, -cy);
            c.Clear(pal.Water);
            using var smooth = new SKPaint { FilterQuality = SKFilterQuality.Medium };
            c.DrawImage(_baseCache, 0, 0, smooth);
            c.Restore();
        }

        // ---- stars at night ----
        if (night > 0.02f)
        {
            using var sp = new SKPaint { IsAntialias = true };
            float t = (float)(now - _started).TotalSeconds;
            foreach (var st in _stars)
            {
                float tw = 0.55f + 0.45f * MathF.Sin(t * 1.3f + st.phase);
                sp.Color = SKColors.White.WithAlpha((byte)(night * tw * 110));
                c.DrawCircle(st.x * w, st.y * h, st.r * ui, sp);
            }
        }

        // ---- clouds drifting with the real wind ----
        if (_s.ShowClouds) DrawClouds(c, w, h, ui, dt, pal);

        // ---- range rings + you-are-here ----
        DrawRings(c, view, pal, ui, now);

        _hits.Clear();
        if (_s.ShowSatellites) DrawSatellites(c, view, pal, ui, now);
        if (_s.ShowFlights) DrawPlanes(c, view, pal, ui, now);

        // ---- interaction ----
        while (_input.Clicks.TryDequeue(out var click))
        {
            var hit = Nearest(click.X, click.Y, 16 * ui);
            _pinned = hit?.Key;
        }
        Hit hover = _input.OverDesktop ? Nearest(_input.X, _input.Y, 14 * ui) : null;
        Hit shown = hover ?? (_pinned != null ? _hits.FirstOrDefault(x => x.Key == _pinned) : null);
        if (shown != null) DrawCard(c, shown, pal, ui, primary, now, isPinned: hover == null || hover.Key == _pinned);

        DrawStatus(c, pal, ui, work, now, sunEl);
    }

    private Hit Nearest(float x, float y, float maxDist)
    {
        Hit best = null; float bd = maxDist * maxDist;
        foreach (var hh in _hits)
        {
            float d = (hh.P.X - x) * (hh.P.X - x) + (hh.P.Y - y) * (hh.P.Y - y);
            if (d < bd) { bd = d; best = hh; }
        }
        return best;
    }

    private void RebuildBase(GRContext gr, View view, Palette pal, float ui, int w, int h, float night)
    {
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surf = gr != null ? SKSurface.Create(gr, false, info) : SKSurface.Create(info);
        if (surf == null) return;
        _map.Render(surf.Canvas, view, pal, ui, _s.ShowLabels);
        surf.Canvas.Flush();
        _baseCache?.Dispose();
        _baseCache = surf.Snapshot();
        _cacheView = view;
        _cacheNight = night;
    }

    private void DrawClouds(SKCanvas c, int w, int h, float ui, float dt, Palette pal)
    {
        double toDir = (_s.WindDirDeg + 180) * Geo.Deg;
        float speed = (float)Math.Clamp(_s.WindKmh * 0.6, 3, 30) * ui;
        _cloudX += (float)Math.Sin(toDir) * speed * dt;
        _cloudY -= (float)Math.Cos(toDir) * speed * dt;
        float cover = (float)Math.Clamp(_s.CloudCover, 0, 1);
        float opacity = 0.05f + 0.5f * cover;
        using var p = new SKPaint { IsAntialias = false, FilterQuality = SKFilterQuality.Low };
        for (int layer = 0; layer < 2; layer++)
        {
            float sc = (layer == 0 ? 3.2f : 1.9f) * ui;
            float k = layer == 0 ? 1f : 1.6f;
            var m = SKMatrix.CreateScale(sc, sc).PostConcat(SKMatrix.CreateTranslation(_cloudX * k + layer * 300, _cloudY * k + layer * 170));
            p.Shader = SKShader.CreateImage(_cloudTex, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, m);
            p.Color = pal.CloudTint.WithAlpha((byte)(255 * opacity * (layer == 0 ? 1f : 0.6f)));
            c.DrawRect(0, 0, w, h, p);
            p.Shader?.Dispose();
        }
        p.Shader = null;
    }

    private void DrawRings(SKCanvas c, View v, Palette pal, float ui, DateTime now)
    {
        var center = new SKPoint(v.Cx, v.Cy);
        if (_s.ShowRings)
        {
            // Faint hairline distance rings, no labels (distances are in the info card instead).
            double step = NiceStep(v.RadiusKm / 2);
            using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f * ui, Color = pal.Accent.WithAlpha(30) };
            for (int i = 1; i <= 2; i++) c.DrawCircle(center, (float)(step * i * v.PxPerKm), ring);
        }
        float pulse = (float)((now - _started).TotalSeconds % 2.5 / 2.5);
        using var dot = new SKPaint { IsAntialias = true, Color = pal.Accent };
        using var halo = new SKPaint { IsAntialias = true, Color = pal.Accent.WithAlpha((byte)(120 * (1 - pulse))) };
        c.DrawCircle(center, (5 + 16 * pulse) * ui, halo);
        using var white = new SKPaint { IsAntialias = true, Color = SKColors.White };
        c.DrawCircle(center, 5 * ui, white);
        c.DrawCircle(center, 3.6f * ui, dot);
    }

    private static double NiceStep(double km)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(km)));
        double n = km / p;
        return (n < 1.5 ? 1 : n < 3.5 ? 2 : n < 7.5 ? 5 : 10) * p;
    }

    private void DrawSatellites(SKCanvas c, View v, Palette pal, float ui, DateTime now)
    {
        var states = _sats.States;
        using var p = new SKPaint { IsAntialias = true };
        using var tail = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round };
        using var lbl = new SKPaint { IsAntialias = true, TextSize = 10.5f * ui, Typeface = _font };
        bool many = states.Length > 400;
        foreach (var s in states)
        {
            var (la, lo) = s.At(now);
            var pt = v.Project(la, lo);
            if (pt.X < -20 || pt.Y < -20 || pt.X > v.Width + 20 || pt.Y > v.Height + 20) continue;
            var col = Palette.SatColor(s.Info.Group);
            bool small = s.Info.Group == "starlink" || s.Info.Group == "oneweb";
            bool station = s.Info.Group == "station";
            float r = (station ? 5.5f : small ? 2.2f : 3.2f) * ui;

            // tail pointing back along the ground track
            var back = v.Project(la - s.DLatPerS * 6, lo - s.DLonPerS * 6);
            var dir = new SKPoint(back.X - pt.X, back.Y - pt.Y);
            float len = dir.Length;
            if (len > 0.01f && !many)
            {
                float tl = (station ? 34 : 22) * ui;
                var end = new SKPoint(pt.X + dir.X / len * tl, pt.Y + dir.Y / len * tl);
                tail.StrokeWidth = r * 0.9f;
                tail.Shader = SKShader.CreateLinearGradient(pt, end, new[] { col.WithAlpha(150), col.WithAlpha(0) }, null, SKShaderTileMode.Clamp);
                c.DrawLine(pt, end, tail);
                tail.Shader.Dispose(); tail.Shader = null;
            }
            p.Color = col.WithAlpha(60);
            c.DrawCircle(pt, r * 2.2f, p);
            p.Color = col;
            c.DrawCircle(pt, r, p);
            if (_s.ShowLabels && (station || (!small && v.RadiusKm < 500)))
            {
                lbl.Color = pal.Label.WithAlpha(200);
                c.DrawText(Short(s.Info.Name), pt.X + r + 4 * ui, pt.Y + 4 * ui, lbl);
            }
            _hits.Add(new Hit { Key = "s:" + s.Info.NoradId, P = pt, Sat = s });
        }
    }

    private void DrawPlanes(SKCanvas c, View v, Palette pal, float ui, DateTime now)
    {
        var planes = _flights.Snapshot();
        using var body = new SKPaint { IsAntialias = true };
        using var edge = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, Color = pal.LabelHalo };
        using var lbl = new SKPaint { IsAntialias = true, TextSize = 10.5f * ui, Typeface = _font };
        using var lblHalo = new SKPaint { IsAntialias = true, TextSize = 10.5f * ui, Typeface = _font, Style = SKPaintStyle.Stroke, StrokeWidth = 3 * ui };
        float size = (v.RadiusKm < 400 ? 15f : 11f) * ui;
        foreach (var a in planes)
        {
            float alpha = a.Alpha(now);
            if (alpha <= 0.01f) continue;
            var (la, lo) = a.At(now);
            var pt = v.Project(la, lo);
            if (pt.X < -30 || pt.Y < -30 || pt.X > v.Width + 30 || pt.Y > v.Height + 30) continue;
            var col = a.OnGround ? new SKColor(0xFF8A8F99) : Palette.Altitude(a.AltFt, pal.Night);
            if (a.Military) col = new SKColor(0xFFE04848);
            body.Color = col.WithAlpha((byte)(255 * alpha));
            edge.Color = pal.LabelHalo.WithAlpha((byte)(pal.LabelHalo.Alpha * alpha));
            c.Save();
            c.Translate(pt.X, pt.Y);
            c.RotateDegrees((float)a.TrackDeg);
            c.Scale(size / 2f);
            edge.StrokeWidth = 2.4f / size;
            c.DrawPath(_planePath, edge);
            c.DrawPath(_planePath, body);
            c.Restore();
            if (_s.ShowLabels && v.RadiusKm < 450 && !string.IsNullOrEmpty(a.Callsign))
            {
                lblHalo.Color = pal.LabelHalo.WithAlpha((byte)(pal.LabelHalo.Alpha * alpha));
                lbl.Color = pal.Label.WithAlpha((byte)(230 * alpha));
                c.DrawText(a.Callsign, pt.X + size * 0.7f, pt.Y + size * 0.75f, lblHalo);
                c.DrawText(a.Callsign, pt.X + size * 0.7f, pt.Y + size * 0.75f, lbl);
            }
            _hits.Add(new Hit { Key = "p:" + a.Hex, P = pt, Plane = a });
        }
    }

    private static string Short(string name) => name.Length > 22 ? name[..22] + "…" : name;

    // ---------------- info card ----------------

    private void DrawCard(SKCanvas c, Hit h, Palette pal, float ui, Rectangle primary, DateTime now, bool isPinned)
    {
        string title; string subtitle; var rows = new List<(string k, string v)>();
        if (h.Plane is { } a)
        {
            var route = _flights.GetRoute(a);
            var reg = string.IsNullOrEmpty(a.OwnerOperator) ? _flights.GetReg(a) : null;
            title = string.IsNullOrEmpty(a.Callsign) ? (string.IsNullOrEmpty(a.Registration) ? a.Hex.ToUpperInvariant() : a.Registration) : a.Callsign;
            subtitle = route?.Airline ?? a.OwnerOperator ?? reg?.Owner ?? "";
            if (route == null && !string.IsNullOrEmpty(a.Callsign)) rows.Add(("Route", "Looking up…"));
            else if (route is { Known: true })
            {
                rows.Add(("From", Join(route.Origin, route.OriginCity)));
                rows.Add(("To", Join(route.Destination, route.DestCity)));
            }
            else rows.Add(("Route", "Not published"));
            rows.Add(("Aircraft", Join(a.Description, a.TypeCode, sep: " · ") is { Length: > 0 } t ? t : (reg != null ? Join(reg.Manufacturer, reg.Type, sep: " ") : "Unknown")));
            if (!string.IsNullOrEmpty(a.Registration)) rows.Add(("Registration", a.Registration));
            string owner = !string.IsNullOrEmpty(a.OwnerOperator) ? a.OwnerOperator : reg?.Owner;
            if (!string.IsNullOrEmpty(owner)) rows.Add(("Owner", owner + (reg?.OwnerCountry is { Length: > 0 } oc ? $" ({oc})" : "")));
            rows.Add(("Built", string.IsNullOrEmpty(a.Year) ? "Not listed" : a.Year));
            rows.Add(("Purpose", FlightService.Purpose(a, route)));
            {
                var (me1, me2) = _s.Location; var (pl, po) = a.At(now);
                double g = Geo.DistanceKm(me1, me2, pl, po), los = Geo.SlantKm(g, a.AltFt * 0.0003048);
                rows.Add(("Distance", $"{g:N0} km ({g * 0.621371:N0} mi) {Geo.Compass(me1, me2, pl, po)} · {los:N0} km line of sight"));
            }
            rows.Add(("Altitude", a.OnGround ? "On the ground" : $"{a.AltFt:N0} ft ({a.AltFt * 0.3048:N0} m)" + (Math.Abs(a.VertRateFpm) > 300 ? (a.VertRateFpm > 0 ? " ▲" : " ▼") : "")));
            rows.Add(("Speed", $"{a.GroundSpeedKt:N0} kt ({a.GroundSpeedKt * 1.852:N0} km/h) · heading {a.TrackDeg:0}°"));
            double age = (now - a.LastSeen).TotalSeconds;
            if (age > 25) rows.Add(("Signal", $"lost {age:0} s ago"));
        }
        else
        {
            var s = h.Sat; var i = s.Info;
            title = i.Name; subtitle = i.Purpose;
            rows.Add(("Owner", Join(i.Operator, i.Country != i.Operator ? i.Country : null)));
            rows.Add(("Launched", Join(i.LaunchDate, SiteName(i.LaunchSite), sep: " from ")));
            if (!string.IsNullOrEmpty(i.Cospar)) rows.Add(("Intl. ID", $"{i.Cospar} · NORAD {i.NoradId}"));
            {
                var (me1, me2) = _s.Location; var (sl, so) = s.At(now);
                double g = Geo.DistanceKm(me1, me2, sl, so), los = Geo.SlantKm(g, s.AltKm);
                rows.Add(("Distance", $"{los:N0} km ({los * 0.621371:N0} mi) away · overhead point {g:N0} km {Geo.Compass(me1, me2, sl, so)}"));
            }
            rows.Add(("Altitude", $"{s.AltKm:N0} km ({s.AltKm * 0.621371:N0} mi)" + (i.Orbit is { Length: > 0 } o ? $" · {o}" : "")));
            rows.Add(("Speed", $"{s.SpeedKmS:0.0} km/s ({s.SpeedKmS * 3600:N0} km/h)"));
            var ageDays = (now - _sats.DataGenerated).TotalDays;
            if (ageDays > 2) rows.Add(("Orbit data", $"{ageDays:0} days old" + (ageDays > 14 ? " — approximate" : "")));
        }

        float pad = 12 * ui, wCard = 400 * ui, lineH = 17 * ui, keyW = 86 * ui;
        using var tTitle = new SKPaint { IsAntialias = true, Typeface = _fontBold, TextSize = 15 * ui, Color = pal.PanelText };
        using var tSub = new SKPaint { IsAntialias = true, Typeface = _font, TextSize = 11.5f * ui, Color = pal.Accent };
        using var tKey = new SKPaint { IsAntialias = true, Typeface = _font, TextSize = 11.5f * ui, Color = pal.PanelDim };
        using var tVal = new SKPaint { IsAntialias = true, Typeface = _font, TextSize = 11.5f * ui, Color = pal.PanelText };
        float hCard = pad * 2 + 20 * ui + (string.IsNullOrEmpty(subtitle) ? 0 : 16 * ui) + 6 * ui + rows.Count * lineH + (isPinned ? 16 * ui : 0);

        float x = h.P.X + 18 * ui, y = h.P.Y + 18 * ui;
        if (x + wCard > primary.Right - 10 * ui) x = h.P.X - 18 * ui - wCard;
        if (y + hCard > primary.Bottom - 50 * ui) y = h.P.Y - 18 * ui - hCard;
        x = Math.Max(primary.Left + 10 * ui, x); y = Math.Max(primary.Top + 10 * ui, y);
        var rect = new SKRoundRect(new SKRect(x, y, x + wCard, y + hCard), 10 * ui);

        using (var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 60), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 8 * ui) })
            c.DrawRoundRect(new SKRoundRect(new SKRect(x, y + 3 * ui, x + wCard, y + hCard + 3 * ui), 10 * ui), shadow);
        using (var bg = new SKPaint { IsAntialias = true, Color = pal.Panel }) c.DrawRoundRect(rect, bg);
        using (var br = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1, Color = pal.PanelBorder }) c.DrawRoundRect(rect, br);
        // marker ring on the object
        using (var mk = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2 * ui, Color = pal.Accent })
            c.DrawCircle(h.P, 13 * ui, mk);

        float cy = y + pad + 15 * ui;
        c.DrawText(Fit(title, tTitle, wCard - pad * 2), x + pad, cy, tTitle);
        if (!string.IsNullOrEmpty(subtitle)) { cy += 17 * ui; c.DrawText(Fit(subtitle, tSub, wCard - pad * 2), x + pad, cy, tSub); }
        cy += 8 * ui;
        foreach (var (k, v) in rows)
        {
            cy += lineH;
            c.DrawText(k, x + pad, cy, tKey);
            c.DrawText(Fit(v ?? "—", tVal, wCard - pad * 2 - keyW), x + pad + keyW, cy, tVal);
        }
        if (isPinned)
        {
            cy += 16 * ui;
            tKey.TextSize = 10 * ui;
            c.DrawText("Pinned — click empty desktop to close", x + pad, cy, tKey);
        }
    }

    private static string Join(string a, string b, string sep = " — ")
    {
        bool ha = !string.IsNullOrWhiteSpace(a), hb = !string.IsNullOrWhiteSpace(b);
        return ha && hb ? a + sep + b : ha ? a : hb ? b : "";
    }

    private static string SiteName(string code) => code switch
    {
        "AFETR" => "Cape Canaveral, USA", "AFWTR" => "Vandenberg, USA", "TYMSC" => "Baikonur, Kazakhstan",
        "PLMSC" => "Plesetsk, Russia", "VOSTO" => "Vostochny, Russia", "JSC" => "Jiuquan, China", "TSC" => "Taiyuan, China",
        "XSC" => "Xichang, China", "WSC" => "Wenchang, China", "YSLA" => "Yellow Sea (sea launch), China", "SRILR" => "Sriharikota, India",
        "TNSTA" => "Tanegashima, Japan", "KSCUT" => "Uchinoura, Japan", "FRGUI" => "Kourou, French Guiana", "RLLB" => "Mahia, New Zealand",
        "WLPIS" => "Wallops Island, USA", "KODAK" => "Kodiak, USA", "SEAL" => "Sea Launch", "SVOBO" => "Svobodny, Russia",
        "KYMSC" => "Kapustin Yar, Russia", "NSC" => "Naro, South Korea", "SEMLS" => "Semnan, Iran", "ERAS" => "Pegasus (air launch)",
        "" or null => null, _ => code,
    };

    private static string Fit(string s, SKPaint p, float maxW)
    {
        if (p.MeasureText(s) <= maxW) return s;
        while (s.Length > 1 && p.MeasureText(s + "…") > maxW) s = s[..^1];
        return s + "…";
    }

    // ---------------- status panel ----------------

    private void DrawStatus(SKCanvas c, Palette pal, float ui, Rectangle work, DateTime now, double sunEl)
    {
        var lines = new List<(string text, SKColor dot)>();
        if (_s.ShowFlights)
        {
            bool live = _flights.Online && (now - _flights.LastSuccess).TotalSeconds < 45;
            string flightText = live ? $"Flights live ({_flights.Source}) · {_flights.Count} aircraft"
                : _flights.LastError != null ? $"Flights offline — {_flights.LastError} · retrying"
                : _flights.LastSuccess == default ? "Flights: connecting…" : "Flights offline — hidden until back online";
            lines.Add((flightText,
                       live ? new SKColor(0xFF3CCB6A) : new SKColor(0xFFE0A030)));
        }
        if (_s.ShowSatellites)
            lines.Add(($"{_sats.Status} · {_sats.States.Length} in view", new SKColor(0xFF6FA8FF)));
        lines.Add((_loc.Status, new SKColor(0xFFB08CFF)));
        if ((now - _started).TotalSeconds < 20)
            lines.Add(("Scroll on the desktop to zoom · hover or click anything for details", pal.PanelDim));

        using var t = new SKPaint { IsAntialias = true, Typeface = _font, TextSize = 11 * ui, Color = pal.PanelText };
        float pad = 9 * ui, lh = 16 * ui;
        float wPanel = lines.Max(l => t.MeasureText(l.text)) + pad * 2 + 14 * ui;
        float hPanel = pad * 2 + lines.Count * lh - 4 * ui;
        float x = work.Left + 14 * ui, y = work.Bottom - 14 * ui - hPanel;
        using (var bg = new SKPaint { IsAntialias = true, Color = pal.Panel.WithAlpha(185) })
            c.DrawRoundRect(new SKRoundRect(new SKRect(x, y, x + wPanel, y + hPanel), 8 * ui), bg);
        using var dot = new SKPaint { IsAntialias = true };
        float ty = y + pad + 9 * ui;
        foreach (var (text, col) in lines)
        {
            dot.Color = col;
            c.DrawCircle(x + pad + 3 * ui, ty - 4 * ui, 3 * ui, dot);
            c.DrawText(text, x + pad + 13 * ui, ty, t);
            ty += lh;
        }
    }

    // ---------------- assets ----------------

    private static SKPath MakePlanePath()
    {
        // Unit airplane pointing north, roughly spanning -1..1.
        var p = new SKPath();
        p.MoveTo(0, -1);
        p.LineTo(0.12f, -0.75f); p.LineTo(0.12f, -0.25f);
        p.LineTo(0.95f, 0.18f); p.LineTo(0.95f, 0.32f); p.LineTo(0.12f, 0.12f);
        p.LineTo(0.1f, 0.62f); p.LineTo(0.38f, 0.82f); p.LineTo(0.38f, 0.93f); p.LineTo(0, 0.85f);
        p.LineTo(-0.38f, 0.93f); p.LineTo(-0.38f, 0.82f); p.LineTo(-0.1f, 0.62f);
        p.LineTo(-0.12f, 0.12f); p.LineTo(-0.95f, 0.32f); p.LineTo(-0.95f, 0.18f); p.LineTo(-0.12f, -0.25f);
        p.LineTo(-0.12f, -0.75f);
        p.Close();
        return p;
    }

    /// <summary>Soft, tileable cloud alpha texture (fractal value noise), generated once at startup.</summary>
    private static SKImage MakeCloudTexture(int n)
    {
        var rnd = new Random(42);
        float[][] grids = new float[5][];
        int[] cells = { 4, 8, 16, 32, 64 };
        for (int o = 0; o < 5; o++) { grids[o] = new float[cells[o] * cells[o]]; for (int i = 0; i < grids[o].Length; i++) grids[o][i] = (float)rnd.NextDouble(); }
        var px = new byte[n * n];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float v = 0, amp = 0.5f, tot = 0;
                for (int o = 0; o < 5; o++)
                {
                    int cn = cells[o];
                    float fx = x * cn / (float)n, fy = y * cn / (float)n;
                    int x0 = (int)fx, y0 = (int)fy; float tx = fx - x0, ty = fy - y0;
                    tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
                    int x1 = (x0 + 1) % cn, y1 = (y0 + 1) % cn;
                    var g = grids[o];
                    float a = g[y0 * cn + x0], b = g[y0 * cn + x1], cc = g[y1 * cn + x0], d = g[y1 * cn + x1];
                    v += amp * (a + (b - a) * tx + (cc - a) * ty + (a - b - cc + d) * tx * ty);
                    tot += amp; amp *= 0.5f;
                }
                v /= tot;
                float s = Math.Clamp((v - 0.48f) / 0.25f, 0, 1);
                px[y * n + x] = (byte)(s * s * (3 - 2 * s) * 255);
            }
        var info = new SKImageInfo(n, n, SKColorType.Alpha8, SKAlphaType.Premul);
        using var data = SKData.CreateCopy(px);
        return SKImage.FromPixels(info, data, n);
    }

    public void Dispose()
    {
        _baseCache?.Dispose();
        _cloudTex?.Dispose();
        _planePath.Dispose();
    }
}
