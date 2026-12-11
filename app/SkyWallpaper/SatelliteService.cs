using System.IO.Compression;
using System.Text.Json;
using SGPdotNET.Observation;
using SGPdotNET.TLE;
using Sat = SGPdotNET.Observation.Satellite;

namespace SkyWallpaper;

internal sealed class SatInfo
{
    public string Name, Country, Operator, Purpose, Group, LaunchDate, LaunchSite, Cospar, Orbit;
    public int NoradId;
    public Sat Model;
    public bool Broken;
}

/// <summary>A satellite currently near the view, with position and velocity sampled for smooth extrapolation.</summary>
internal sealed class SatState
{
    public SatInfo Info;
    public double Lat, Lon, AltKm, DLatPerS, DLonPerS, SpeedKmS;
    public DateTime T0;

    public (double lat, double lon) At(DateTime t)
    {
        double dt = (t - T0).TotalSeconds;
        return (Lat + DLatPerS * dt, Geo.WrapLon(Lon + DLonPerS * dt));
    }
}

/// <summary>
/// Downloads the daily satellite file from GitHub, caches it, and propagates orbits locally with SGP4.
/// Works fully offline from the cached file; orbits just get gradually less precise as it ages.
/// </summary>
internal sealed class SatelliteService
{
    public const string DataUrl = "https://github.com/Jerson2523/sky-wallpaper-data/releases/download/data/satellites.json.gz";
    private static string CachePath => Path.Combine(Settings.CacheDir, "satellites.json.gz");

    private readonly Settings _settings;
    private readonly Func<View?> _view;
    private readonly Func<bool> _paused;
    private volatile List<SatInfo> _all = new();
    private volatile List<SatInfo> _candidates = new();
    private volatile SatState[] _states = Array.Empty<SatState>();

    public DateTime DataGenerated { get; private set; }
    public string Status { get; private set; } = "Loading satellite data…";
    public int Total => _all.Count;
    public SatState[] States => _states;

    public SatelliteService(Settings s, Func<View?> view, Func<bool> paused) { _settings = s; _view = view; _paused = paused; }

    public void Start(CancellationToken ct)
    {
        Task.Run(() => DataLoop(ct), ct);
        new Thread(() => PropagateLoop(ct)) { IsBackground = true, Name = "SatPropagation", Priority = ThreadPriority.BelowNormal }.Start();
    }

    private async Task DataLoop(CancellationToken ct)
    {
        if (File.Exists(CachePath))
        {
            try { Load(await File.ReadAllBytesAsync(CachePath, ct)); } catch (Exception e) { Status = "Cached satellite data unreadable: " + e.Message; }
        }
        while (!ct.IsCancellationRequested)
        {
            bool stale = DataGenerated == default || DateTime.UtcNow - DataGenerated > TimeSpan.FromHours(20);
            if (stale || ForceRefresh)
            {
                ForceRefresh = false;
                try
                {
                    var bytes = await Http.Client.GetByteArrayAsync(DataUrl, ct);
                    Load(bytes);
                    Directory.CreateDirectory(Settings.CacheDir);
                    await File.WriteAllBytesAsync(CachePath + ".tmp", bytes, ct);
                    File.Move(CachePath + ".tmp", CachePath, true);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    UpdateStatus(offline: true);
                }
            }
            for (int i = 0; i < 60 * 60 && !ct.IsCancellationRequested && !ForceRefresh; i++) // re-check hourly
                await Task.Delay(1000, ct).ContinueWith(_ => { });
        }
    }

    public volatile bool ForceRefresh;

    private void Load(byte[] gz)
    {
        using var ms = new MemoryStream(gz);
        using var z = new GZipStream(ms, CompressionMode.Decompress);
        using var doc = JsonDocument.Parse(z);
        var root = doc.RootElement;
        var list = new List<SatInfo>();
        foreach (var e in root.GetProperty("sats").EnumerateArray())
        {
            try
            {
                string name = e.GetProperty("n").GetString();
                var tle = new Tle(name, e.GetProperty("l1").GetString(), e.GetProperty("l2").GetString());
                list.Add(new SatInfo
                {
                    Name = name, NoradId = e.GetProperty("id").GetInt32(), Model = new Sat(tle),
                    Country = Str(e, "c"), Operator = Str(e, "op"), Purpose = Str(e, "p"), Group = Str(e, "g"),
                    LaunchDate = Str(e, "ld"), LaunchSite = Str(e, "ls"), Cospar = Str(e, "cos"), Orbit = Str(e, "o"),
                });
            }
            catch { /* skip malformed entries */ }
        }
        DataGenerated = DateTime.Parse(root.GetProperty("generated").GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        _all = list;
        UpdateStatus(offline: false);
    }

    private void UpdateStatus(bool offline)
    {
        if (DataGenerated == default) { Status = offline ? "Satellite data: offline, nothing cached yet" : "Loading satellite data…"; return; }
        var age = DateTime.UtcNow - DataGenerated;
        string ageText = age.TotalHours < 24 ? "today" : $"{(int)age.TotalDays} day{((int)age.TotalDays == 1 ? "" : "s")} old";
        Status = $"Satellite orbits: {ageText}" + (age.TotalDays > 14 ? " — positions approximate" : "") + (offline ? " (offline)" : "");
    }

    private static string Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";

    private bool Wanted(SatInfo s) => s.Group switch
    {
        "starlink" => _settings.ShowStarlink,
        "oneweb" => _settings.ShowOneWeb,
        "debris" => false,
        _ => _settings.ShowOtherSats,
    };

    private static bool TryPredict(SatInfo s, DateTime t, out double lat, out double lon, out double alt)
    {
        lat = lon = alt = 0;
        if (s.Broken) return false;
        try
        {
            var geo = s.Model.Predict(t).ToGeodetic();
            lat = geo.Latitude.Degrees; lon = geo.Longitude.Degrees; alt = geo.Altitude;
            if (double.IsNaN(lat) || double.IsNaN(lon) || alt < 80) { s.Broken = true; return false; }
            return true;
        }
        catch { s.Broken = true; return false; } // decayed or invalid orbit
    }

    /// <summary>
    /// Every few seconds: sweep all satellites to find the ones near the view (cheap enough at low rate).
    /// 20 times a second: refresh position + velocity for just those, so the renderer can extrapolate every frame.
    /// </summary>
    private void PropagateLoop(CancellationToken ct)
    {
        DateTime lastSweep = DateTime.MinValue;
        double lastSweepRadius = -1, lastLat = 999, lastLon = 999;
        while (!ct.IsCancellationRequested)
        {
            if (_paused() || !_settings.ShowSatellites || _view() is not View v) { Thread.Sleep(250); continue; }
            var now = DateTime.UtcNow;
            double extent = v.ExtentKm;
            bool viewChanged = Math.Abs(extent - lastSweepRadius) > extent * 0.15 || Math.Abs(v.Lat0 - lastLat) > 0.05 || Math.Abs(v.Lon0 - lastLon) > 0.05;
            if ((now - lastSweep).TotalSeconds > 4 || viewChanged)
            {
                lastSweep = now; lastSweepRadius = extent; lastLat = v.Lat0; lastLon = v.Lon0;
                double reach = extent + 180; // satellites move up to ~32 km in 4 s; generous margin
                var found = new List<SatInfo>();
                foreach (var s in _all)
                {
                    if (!Wanted(s)) continue;
                    if (TryPredict(s, now, out var la, out var lo, out _) && Geo.DistanceKm(v.Lat0, v.Lon0, la, lo) < reach)
                        found.Add(s);
                }
                if (found.Count > 2500) // zoomed far out: keep the nearest
                    found = found.OrderBy(s => { TryPredict(s, now, out var a, out var b, out _); return Geo.DistanceKm(v.Lat0, v.Lon0, a, b); }).Take(2500).ToList();
                _candidates = found;
            }

            var cands = _candidates;
            var states = new List<SatState>(cands.Count);
            var t1 = now.AddSeconds(1);
            foreach (var s in cands)
            {
                if (!TryPredict(s, now, out var la, out var lo, out var alt) || !TryPredict(s, t1, out var la1, out var lo1, out _)) continue;
                double dLat = la1 - la, dLon = Geo.WrapLon(lo1 - lo);
                double speed = Math.Sqrt(Math.Pow(dLat * 110.574, 2) + Math.Pow(dLon * 111.32 * Math.Cos(la * Geo.Deg), 2)) * (6371 + alt) / 6371;
                states.Add(new SatState { Info = s, Lat = la, Lon = lo, AltKm = alt, DLatPerS = dLat, DLonPerS = dLon, SpeedKmS = speed, T0 = now });
            }
            _states = states.ToArray();
            Thread.Sleep(50);
        }
    }
}
