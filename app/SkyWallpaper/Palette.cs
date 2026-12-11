using SkiaSharp;

namespace SkyWallpaper;

/// <summary>Map colours, blended continuously from day to night by the sun's real elevation.</summary>
internal sealed class Palette
{
    public float Night; // 0 = full day, 1 = full night
    public SKColor Water, Land, Coast, Borders, States, RoadMajor, RoadMinor, Label, LabelHalo, PlaceDot, CityGlow;
    public SKColor Panel, PanelText, PanelDim, PanelBorder, Accent, CloudTint;

    public static float NightFactor(double sunElevationDeg)
    {
        // Day above +4 degrees, full night below -12 degrees (end of nautical twilight), smooth in between.
        double t = Math.Clamp((4 - sunElevationDeg) / 16.0, 0, 1);
        return (float)(t * t * (3 - 2 * t));
    }

    public static Palette For(float night)
    {
        SKColor L(uint day, uint nite) => Lerp(new SKColor(day), new SKColor(nite), night);
        return new Palette
        {
            Night = night,
            Water = L(0xFF9CC7E3, 0xFF050A16),
            Land = L(0xFFEEF0E4, 0xFF0E1526),
            Coast = L(0xFF6F9CBC, 0xFF233657),
            Borders = L(0xFF9C7FA0, 0xFF4B3F6B),
            States = L(0xFFB9AFBF, 0xFF2B3550),
            RoadMajor = L(0xFFF0B566, 0xFF3A3A4E),
            RoadMinor = L(0xFFDCD2BE, 0xFF1F273B),
            Label = L(0xFF3D4450, 0xFF8EA0C4),
            LabelHalo = L(0xCCFFFFFF, 0xAA050A16),
            PlaceDot = L(0xFF56606E, 0xFFFFD9A0),
            CityGlow = new SKColor(0xFFFFC27A),
            Panel = L(0xF2FFFFFF, 0xEE101828),
            PanelText = L(0xFF1C2330, 0xFFE6ECF7),
            PanelDim = L(0xFF5B6575, 0xFF8D9AB3),
            PanelBorder = L(0x33000000, 0x40FFFFFF),
            Accent = L(0xFF2F6FDE, 0xFF7FB2FF),
            CloudTint = L(0xFFFFFFFF, 0xFF6B7690),
        };
    }

    public static SKColor Lerp(SKColor a, SKColor b, float t) => new(
        (byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t),
        (byte)(a.Blue + (b.Blue - a.Blue) * t), (byte)(a.Alpha + (b.Alpha - a.Alpha) * t));

    /// <summary>Plane colour by altitude: warm when low, cool when high.</summary>
    public static SKColor Altitude(double ft, float night)
    {
        float t = (float)Math.Clamp(ft / 40000.0, 0, 1);
        var low = new SKColor(0xFFFF7A2F); var mid = new SKColor(0xFFE8C21E); var high = new SKColor(0xFF1FA2FF);
        var c = t < 0.5f ? Lerp(low, mid, t * 2) : Lerp(mid, high, (t - 0.5f) * 2);
        return night > 0.5f ? Lerp(c, SKColors.White, 0.15f) : Lerp(c, SKColors.Black, 0.12f);
    }

    public static SKColor SatColor(string group) => group switch
    {
        "starlink" => new SKColor(0xFF9FB4D8),
        "oneweb" => new SKColor(0xFFB59FD8),
        "station" => new SKColor(0xFFFFC94D),
        "gnss" => new SKColor(0xFF5FE08A),
        "weather" => new SKColor(0xFF4DD8E8),
        "earthobs" => new SKColor(0xFFE07FD0),
        "military" => new SKColor(0xFFFF5D5D),
        "comms" => new SKColor(0xFF6FA8FF),
        "science" => new SKColor(0xFFFFFFFF),
        _ => new SKColor(0xFFDDE3EE),
    };
}
