using System.Text.Json;

namespace SkyWallpaper;

public sealed class Settings
{
    // Location
    public bool UseManualLocation { get; set; }
    public double ManualLat { get; set; } = 36.1859;
    public double ManualLon { get; set; } = -94.5405;
    public double LastLat { get; set; } = 36.1859;   // John Brown University, until Windows reports a location
    public double LastLon { get; set; } = -94.5405;
    public string LastLocationSource { get; set; } = "default";
    public DateTime LastLocationTime { get; set; }

    // View & performance
    public double ViewRadiusKm { get; set; } = 200;
    public int FpsCap { get; set; } = 180;
    public bool VSync { get; set; } = true;
    public bool GpuRendering { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool PauseWhenCovered { get; set; } = true;

    // Layers
    public bool ShowFlights { get; set; } = true;
    public bool ShowSatellites { get; set; } = true;
    public bool ShowStarlink { get; set; } = true;
    public bool ShowOneWeb { get; set; } = true;
    public bool ShowOtherSats { get; set; } = true;
    public bool ShowLabels { get; set; } = true;
    public bool ShowClouds { get; set; } = true;
    public bool ShowRings { get; set; } = true;

    // Last known weather, used offline
    public double CloudCover { get; set; } = 0.3;
    public double WindDirDeg { get; set; } = 270;
    public double WindKmh { get; set; } = 12;
    public DateTime WeatherTime { get; set; }

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SkyWallpaper");
    public static string CacheDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyWallpaper");
    private static string FilePath => Path.Combine(Dir, "settings.json");
    private static readonly object Gate = new();

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, FilePath, true);
            }
            catch { }
        }
    }

    public (double lat, double lon) Location => UseManualLocation ? (ManualLat, ManualLon) : (LastLat, LastLon);
}

public static class Geo
{
    public const double Deg = Math.PI / 180;

    public static double WrapLon(double d)
    {
        d %= 360;
        if (d > 180) d -= 360;
        if (d < -180) d += 360;
        return d;
    }

    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        double dLat = (lat2 - lat1) * Deg, dLon = (lon2 - lon1) * Deg;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(lat1 * Deg) * Math.Cos(lat2 * Deg) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 6371.0 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    /// <summary>Compass direction from point 1 to point 2, e.g. "NE".</summary>
    public static string Compass(double lat1, double lon1, double lat2, double lon2)
    {
        double y = Math.Sin(WrapLon(lon2 - lon1) * Deg) * Math.Cos(lat2 * Deg);
        double x = Math.Cos(lat1 * Deg) * Math.Sin(lat2 * Deg) - Math.Sin(lat1 * Deg) * Math.Cos(lat2 * Deg) * Math.Cos(WrapLon(lon2 - lon1) * Deg);
        double brg = (Math.Atan2(y, x) / Deg + 360) % 360;
        string[] names = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
        return names[(int)Math.Round(brg / 45) % 8];
    }

    /// <summary>Straight-line distance from a point on the ground to something at an altitude above another point.</summary>
    public static double SlantKm(double groundKm, double altKm)
    {
        const double R = 6371.0;
        double theta = groundKm / R;
        return Math.Sqrt(R * R + (R + altKm) * (R + altKm) - 2 * R * (R + altKm) * Math.Cos(theta));
    }

    /// <summary>Sun elevation in degrees (NOAA approximation, good to ~0.1 degree).</summary>
    public static double SunElevation(DateTime utc, double lat, double lon)
    {
        double jd = utc.ToOADate() + 2415018.5;
        double t = (jd - 2451545.0) / 36525.0;
        double l0 = (280.46646 + t * (36000.76983 + t * 0.0003032)) % 360;
        double m = 357.52911 + t * (35999.05029 - 0.0001537 * t);
        double e = 0.016708634 - t * (0.000042037 + 0.0000001267 * t);
        double c = Math.Sin(m * Deg) * (1.914602 - t * (0.004817 + 0.000014 * t)) +
                   Math.Sin(2 * m * Deg) * (0.019993 - 0.000101 * t) + Math.Sin(3 * m * Deg) * 0.000289;
        double trueLong = l0 + c;
        double omega = 125.04 - 1934.136 * t;
        double lambda = trueLong - 0.00569 - 0.00478 * Math.Sin(omega * Deg);
        double eps0 = 23 + (26 + (21.448 - t * (46.815 + t * (0.00059 - t * 0.001813))) / 60) / 60;
        double eps = eps0 + 0.00256 * Math.Cos(omega * Deg);
        double decl = Math.Asin(Math.Sin(eps * Deg) * Math.Sin(lambda * Deg));
        double y = Math.Tan(eps * Deg / 2); y *= y;
        double eqTime = 4 / Deg * (y * Math.Sin(2 * l0 * Deg) - 2 * e * Math.Sin(m * Deg) +
                        4 * e * y * Math.Sin(m * Deg) * Math.Cos(2 * l0 * Deg) -
                        0.5 * y * y * Math.Sin(4 * l0 * Deg) - 1.25 * e * e * Math.Sin(2 * m * Deg));
        double minutes = utc.TimeOfDay.TotalMinutes;
        double trueSolar = (minutes + eqTime + 4 * lon) % 1440;
        double hourAngle = trueSolar / 4 < 0 ? trueSolar / 4 + 180 : trueSolar / 4 - 180;
        double cosZen = Math.Sin(lat * Deg) * Math.Sin(decl) + Math.Cos(lat * Deg) * Math.Cos(decl) * Math.Cos(hourAngle * Deg);
        return 90 - Math.Acos(Math.Clamp(cosZen, -1, 1)) / Deg;
    }
}
