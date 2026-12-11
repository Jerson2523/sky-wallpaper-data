using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SkyWallpaper;

internal static class Http
{
    public static readonly HttpClient Client = Create();
    private static HttpClient Create()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        }) { Timeout = TimeSpan.FromSeconds(35) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SkyWallpaper", "1.0"));
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(+https://github.com/Jerson2523/sky-wallpaper-data)"));
        return c;
    }
}

internal sealed class Route
{
    public string Airline, Origin, OriginCity, Destination, DestCity;
    public bool Known;
}

internal sealed class AircraftReg { public string Owner, OwnerCountry, Manufacturer, Type; }

internal sealed class Aircraft
{
    public string Hex, Callsign, Registration, TypeCode, Description, OwnerOperator, Year, Category, Squawk;
    public bool Military, OnGround;
    public double Lat, Lon, AltFt, GroundSpeedKt, TrackDeg, VertRateFpm;
    public DateTime ReportTime, LastSeen, FirstSeen;
    // Smoothing: when a fresh report disagrees with our extrapolation, glide to it instead of jumping.
    public double CorrLat, CorrLon;
    public DateTime CorrStart;

    public (double lat, double lon) At(DateTime t)
    {
        double dt = Math.Clamp((t - ReportTime).TotalSeconds, 0, 60);
        double km = GroundSpeedKt * 1.852 / 3600 * dt;
        double tr = TrackDeg * Geo.Deg;
        double lat = Lat + km * Math.Cos(tr) / 110.574;
        double lon = Lon + km * Math.Sin(tr) / (111.32 * Math.Max(0.05, Math.Cos(Lat * Geo.Deg)));
        double k = Math.Clamp((t - CorrStart).TotalSeconds / 1.2, 0, 1);
        k = 1 - (1 - k) * (1 - k); // ease-out
        return (lat + CorrLat * (1 - k), lon + CorrLon * (1 - k));
    }

    /// <summary>Visibility: fades in when first seen, fades out when reports stop (e.g. offline).</summary>
    public float Alpha(DateTime now)
    {
        double sinceFirst = (now - FirstSeen).TotalSeconds, sinceSeen = (now - LastSeen).TotalSeconds;
        double fadeIn = Math.Clamp(sinceFirst / 1.0, 0, 1);
        double fadeOut = Math.Clamp(1 - (sinceSeen - 35) / 10.0, 0, 1);
        return (float)(fadeIn * fadeOut);
    }
}

/// <summary>Live aircraft from adsb.lol (community ADS-B network, no key). Routes from adsbdb.com, looked up only on hover.</summary>
internal sealed class FlightService
{
    private readonly Settings _settings;
    private readonly Func<View?> _view;
    private readonly Func<bool> _paused;
    private readonly object _gate = new();
    private readonly Dictionary<string, Aircraft> _planes = new();
    private readonly ConcurrentDictionary<string, Route> _routes = new();
    private readonly ConcurrentDictionary<string, AircraftReg> _regs = new();
    private readonly ConcurrentDictionary<string, byte> _pending = new();

    public bool Online { get; private set; }
    public string LastError { get; private set; }
    public string Source { get; private set; } = "adsb.lol";
    private int _sourceIndex;
    private readonly Dictionary<string, string> _errors = new();
    private DateTime _lastErrorLog = DateTime.MinValue;
    private static readonly (string name, string fmt)[] Sources =
    {
        ("adsb.lol", "https://api.adsb.lol/v2/point/{0:F4}/{1:F4}/{2}"),
        ("airplanes.live", "https://api.airplanes.live/v2/point/{0:F4}/{1:F4}/{2}"),
    };
    public DateTime LastSuccess { get; private set; }
    public int Count { get; private set; }

    public FlightService(Settings s, Func<View?> view, Func<bool> paused) { _settings = s; _view = view; _paused = paused; }

    public void Start(CancellationToken ct) => Task.Run(() => Loop(ct), ct);

    public List<Aircraft> Snapshot()
    {
        lock (_gate) return _planes.Values.ToList();
    }

    private async Task Loop(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            int waitS = 10;
            if (_settings.ShowFlights && !_paused() && _view() is View v)
            {
                try
                {
                    await Poll(v, ct);
                    failures = 0; Online = true; LastSuccess = DateTime.UtcNow; LastError = null; _errors.Clear();
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    failures++;
                    Online = false;
                    _errors[Source] = Describe(e);
                    LastError = string.Join("; ", _errors.Select(kv => $"{kv.Key}: {kv.Value}"));
                    if ((DateTime.UtcNow - _lastErrorLog).TotalMinutes > 2) { RenderLoop.Log("Flights " + LastError); _lastErrorLog = DateTime.UtcNow; }
                    _sourceIndex = (_sourceIndex + 1) % Sources.Length; // try the other source next time
                    waitS = failures <= Sources.Length ? 2 : Math.Min(60, 10 * (failures - Sources.Length));
                }
            }
            else waitS = 2;
            Prune();
            try { await Task.Delay(TimeSpan.FromSeconds(waitS), ct); } catch { }
        }
    }

    private async Task Poll(View v, CancellationToken ct)
    {
        int nm = (int)Math.Clamp(v.ExtentKm / 1.852, 10, 160); // big radii return huge, slow responses
        var src = Sources[_sourceIndex];
        Source = src.name;
        string url = string.Format(System.Globalization.CultureInfo.InvariantCulture, src.fmt, v.Lat0, v.Lon0, nm);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await Http.Client.GetAsync(url, cts.Token);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync(ct));
        var now = DateTime.UtcNow;
        if (!doc.RootElement.TryGetProperty("ac", out var ac)) return;
        lock (_gate)
        {
            foreach (var a in ac.EnumerateArray())
            {
                if (!a.TryGetProperty("lat", out var latE) || !a.TryGetProperty("lon", out var lonE)) continue;
                string hex = S(a, "hex");
                if (string.IsNullOrEmpty(hex)) continue;
                double lat = latE.GetDouble(), lon = lonE.GetDouble();
                double seenPos = D(a, "seen_pos", 0);
                var reportTime = now.AddSeconds(-seenPos);
                bool isNew = !_planes.TryGetValue(hex, out var p);
                if (isNew) { p = new Aircraft { Hex = hex, FirstSeen = now }; _planes[hex] = p; }
                else
                {
                    var (pl, po) = p.At(now);
                    p.Lat = lat; p.Lon = lon;
                    p.GroundSpeedKt = D(a, "gs", p.GroundSpeedKt); p.TrackDeg = D(a, "track", p.TrackDeg);
                    p.ReportTime = reportTime;
                    var (nl, no) = p.At(now);
                    p.CorrLat = pl - nl; p.CorrLon = Geo.WrapLon(po - no); p.CorrStart = now;
                    if (Math.Abs(p.CorrLat) > 0.3 || Math.Abs(p.CorrLon) > 0.3) { p.CorrLat = 0; p.CorrLon = 0; }
                }
                p.Lat = lat; p.Lon = lon; p.ReportTime = reportTime; p.LastSeen = now;
                p.GroundSpeedKt = D(a, "gs", p.GroundSpeedKt);
                p.TrackDeg = D(a, "track", D(a, "true_heading", p.TrackDeg));
                p.Callsign = S(a, "flight").Trim();
                p.Registration = S(a, "r"); p.TypeCode = S(a, "t"); p.Description = S(a, "desc");
                p.OwnerOperator = S(a, "ownOp"); p.Year = S(a, "year"); p.Category = S(a, "category"); p.Squawk = S(a, "squawk");
                p.Military = a.TryGetProperty("dbFlags", out var f) && f.ValueKind == JsonValueKind.Number && (f.GetInt32() & 1) != 0;
                if (a.TryGetProperty("alt_baro", out var alt))
                {
                    if (alt.ValueKind == JsonValueKind.String) { p.OnGround = true; p.AltFt = 0; }
                    else { p.OnGround = false; p.AltFt = alt.GetDouble(); }
                }
                else p.AltFt = D(a, "alt_geom", p.AltFt);
                p.VertRateFpm = D(a, "baro_rate", D(a, "geom_rate", 0));
            }
            Count = _planes.Count;
        }
    }

    private static string Describe(Exception e) => e switch
    {
        TaskCanceledException => "timed out",
        HttpRequestException h when h.InnerException is System.Net.Sockets.SocketException se => "network error (" + se.SocketErrorCode + ")",
        HttpRequestException h when h.InnerException is System.Security.Authentication.AuthenticationException => "secure connection blocked (network filter?)",
        HttpRequestException h => h.Message,
        _ => e.GetType().Name + ": " + e.Message,
    };

    private void Prune()
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var k in _planes.Where(kv => (now - kv.Value.LastSeen).TotalSeconds > 50).Select(kv => kv.Key).ToList())
                _planes.Remove(k);
            Count = _planes.Count;
        }
    }

    // ---------- On-demand details (only for the plane under the mouse) ----------

    public Route GetRoute(Aircraft a)
    {
        var cs = a.Callsign;
        if (string.IsNullOrWhiteSpace(cs)) return null;
        if (_routes.TryGetValue(cs, out var r)) return r;
        if (_pending.TryAdd("r:" + cs, 0)) _ = Task.Run(() => FetchRoute(cs));
        return null;
    }

    public AircraftReg GetReg(Aircraft a)
    {
        if (_regs.TryGetValue(a.Hex, out var r)) return r;
        if (_pending.TryAdd("a:" + a.Hex, 0)) _ = Task.Run(() => FetchReg(a.Hex));
        return null;
    }

    private async Task FetchRoute(string cs)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.Client.GetStringAsync("https://api.adsbdb.com/v0/callsign/" + Uri.EscapeDataString(cs)));
            var route = new Route();
            if (doc.RootElement.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.Object &&
                resp.TryGetProperty("flightroute", out var fr))
            {
                route.Known = true;
                if (fr.TryGetProperty("airline", out var al) && al.ValueKind == JsonValueKind.Object) route.Airline = S(al, "name");
                if (fr.TryGetProperty("origin", out var o)) { route.Origin = Airport(o); route.OriginCity = City(o); }
                if (fr.TryGetProperty("destination", out var d)) { route.Destination = Airport(d); route.DestCity = City(d); }
            }
            _routes[cs] = route;
        }
        catch { await Task.Delay(30000); }
        finally { _pending.TryRemove("r:" + cs, out _); }
    }

    private async Task FetchReg(string hex)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.Client.GetStringAsync("https://api.adsbdb.com/v0/aircraft/" + hex));
            var reg = new AircraftReg();
            if (doc.RootElement.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.Object &&
                resp.TryGetProperty("aircraft", out var a))
            {
                reg.Owner = S(a, "registered_owner"); reg.OwnerCountry = S(a, "registered_owner_country_name");
                reg.Manufacturer = S(a, "manufacturer"); reg.Type = S(a, "type");
            }
            _regs[hex] = reg;
        }
        catch { await Task.Delay(30000); }
        finally { _pending.TryRemove("a:" + hex, out _); }
    }

    private static string Airport(JsonElement e) =>
        e.ValueKind != JsonValueKind.Object ? null : $"{S(e, "iata_code")} {S(e, "name")}".Trim();
    private static string City(JsonElement e) =>
        e.ValueKind != JsonValueKind.Object ? null : string.Join(", ", new[] { S(e, "municipality"), S(e, "country_name") }.Where(x => !string.IsNullOrEmpty(x)));

    private static string S(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        } : "";

    private static double D(JsonElement e, string k, double fallback) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    public static string Purpose(Aircraft a, Route r)
    {
        if (a.Military) return "Military";
        string airline = r?.Airline ?? a.OwnerOperator ?? "";
        string[] cargo = { "FedEx", "Federal Express", "UPS", "United Parcel", "DHL", "Atlas", "Kalitta", "Cargo", "Polar", "ABX", "Amazon", "Prime Air", "Western Global", "Cargolux" };
        if (cargo.Any(c => airline.Contains(c, StringComparison.OrdinalIgnoreCase))) return "Cargo flight";
        if (a.Category == "A7") return "Helicopter";
        if (r is { Known: true }) return "Scheduled passenger flight";
        if (a.Category is "A1" or "A2") return "Private / general aviation";
        if (a.Category == "B6") return "Drone (UAV)";
        return "Not published (likely private or charter)";
    }
}
