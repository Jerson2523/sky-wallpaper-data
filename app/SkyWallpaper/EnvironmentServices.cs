using System.Text.Json;
using Windows.Devices.Geolocation;

namespace SkyWallpaper;

/// <summary>Cloud cover and wind from Open-Meteo (free, no key). Last values are kept for offline use.</summary>
internal sealed class WeatherService
{
    private readonly Settings _s;
    public WeatherService(Settings s) { _s = s; }
    public volatile bool ForceRefresh;

    public void Start(CancellationToken ct) => Task.Run(async () =>
    {
        while (!ct.IsCancellationRequested)
        {
            if (ForceRefresh || DateTime.UtcNow - _s.WeatherTime > TimeSpan.FromMinutes(30))
            {
                ForceRefresh = false;
                try
                {
                    var (lat, lon) = _s.Location;
                    string url = FormattableString.Invariant(
                        $"https://api.open-meteo.com/v1/forecast?latitude={lat:F3}&longitude={lon:F3}&current=cloud_cover,wind_speed_10m,wind_direction_10m");
                    using var doc = JsonDocument.Parse(await Http.Client.GetStringAsync(url, ct));
                    var cur = doc.RootElement.GetProperty("current");
                    _s.CloudCover = cur.GetProperty("cloud_cover").GetDouble() / 100.0;
                    _s.WindKmh = cur.GetProperty("wind_speed_10m").GetDouble();
                    _s.WindDirDeg = cur.GetProperty("wind_direction_10m").GetDouble();
                    _s.WeatherTime = DateTime.UtcNow;
                    _s.Save();
                }
                catch { /* offline: keep last known weather */ }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch { }
        }
    }, ct);
}

/// <summary>Location from Windows Location services, refreshed every 15 minutes. Falls back to the last known place.</summary>
internal sealed class LocationService
{
    private readonly Settings _s;
    private readonly WeatherService _weather;
    public string Status { get; private set; } = "Locating…";
    public LocationService(Settings s, WeatherService w) { _s = s; _weather = w; }

    public async void StartOnUiThread(CancellationToken ct)
    {
        Geolocator geo = null;
        try
        {
            var access = await Geolocator.RequestAccessAsync();
            if (access == GeolocationAccessStatus.Allowed) geo = new Geolocator { DesiredAccuracy = PositionAccuracy.Default };
            else Status = "Windows Location is off — using last known place (turn it on in Settings › Privacy & security › Location)";
        }
        catch (Exception e) { Status = "Windows Location unavailable: " + e.Message; }

        while (!ct.IsCancellationRequested)
        {
            if (_s.UseManualLocation) Status = "Location: set manually";
            else if (geo != null)
            {
                try
                {
                    var pos = await geo.GetGeopositionAsync(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(20));
                    double lat = pos.Coordinate.Point.Position.Latitude, lon = pos.Coordinate.Point.Position.Longitude;
                    bool moved = Geo.DistanceKm(lat, lon, _s.LastLat, _s.LastLon) > 5;
                    _s.LastLat = lat; _s.LastLon = lon; _s.LastLocationSource = "Windows Location"; _s.LastLocationTime = DateTime.UtcNow;
                    _s.Save();
                    if (moved) _weather.ForceRefresh = true;
                    Status = "Location: Windows Location";
                }
                catch { Status = "Location: last known (Windows couldn't get a fix)"; }
            }
            try { await Task.Delay(TimeSpan.FromMinutes(15), ct); } catch { }
        }
    }
}
