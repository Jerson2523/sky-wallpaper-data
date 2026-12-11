using SkiaSharp;

namespace SkyWallpaper;

/// <summary>
/// Headless self-test used by CI: SkyWallpaper.exe --render-test &lt;folder&gt;
/// Fetches real data, renders day / night / hover frames to PNG without touching the desktop.
/// </summary>
internal static class RenderTest
{
    public static void Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new List<string>();
        var places = new[] { ("siloam-springs", 36.1859, -94.5405), ("atlanta", 33.749, -84.388) };
        foreach (var (name, lat, lon) in places)
        {
            var s = new Settings { UseManualLocation = true, ManualLat = lat, ManualLon = lon, ViewRadiusKm = 200, LastLocationSource = "test" };
            var input = new Input();
            Scene scene = null;
            Func<View?> view = () => scene?.CurrentView;
            var cts = new CancellationTokenSource();
            var flights = new FlightService(s, view, () => false);
            var sats = new SatelliteService(s, view, () => false);
            var weather = new WeatherService(s);
            var loc = new LocationService(s, weather);
            scene = new Scene(Basemap.LoadEmbedded(), s, flights, sats, loc, input);

            const int W = 1920, H = 1080;
            var primary = new Rectangle(0, 0, W, H); var work = new Rectangle(0, 0, W, H - 48);
            using var surf = SKSurface.Create(new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul));
            scene.Render(surf.Canvas, null, W, H, primary, work, 1f, DateTime.UtcNow, 0.016f); // establishes the view
            flights.Start(cts.Token); sats.Start(cts.Token); weather.Start(cts.Token);
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline && (flights.Count == 0 || sats.States.Length == 0)) Thread.Sleep(500);
            Thread.Sleep(1500);

            void Save(string tag)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 3; i++) scene.Render(surf.Canvas, null, W, H, primary, work, 1f, DateTime.UtcNow, 0.016f);
                double ms = sw.Elapsed.TotalMilliseconds / 3;
                using var img = surf.Snapshot(); using var data = img.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(Path.Combine(outDir, $"{name}-{tag}.png"), data.ToArray());
                log.Add($"{name} {tag}: {ms:0.0} ms/frame (CPU)");
            }

            scene.NightOverride = 0f; Save("day");
            scene.NightOverride = 1f; Save("night");
            scene.NightOverride = null;
            // Hover the nearest plane to the centre, then the nearest satellite.
            var plane = flights.Snapshot().OrderBy(a => Geo.DistanceKm(lat, lon, a.Lat, a.Lon)).FirstOrDefault();
            if (plane != null)
            {
                flights.GetRoute(plane); flights.GetReg(plane); Thread.Sleep(4000);
                var v = scene.CurrentView.Value; var (pl, po) = plane.At(DateTime.UtcNow); var p = v.Project(pl, po);
                input.X = (int)p.X; input.Y = (int)p.Y; input.OverDesktop = true;
                Save("hover-plane");
            }
            var sat = sats.States.OrderBy(x => x.Info.Group == "starlink" ? 1 : 0).FirstOrDefault();
            if (sat != null)
            {
                var v = scene.CurrentView.Value; var (sl, so) = sat.At(DateTime.UtcNow); var p = v.Project(sl, so);
                input.X = (int)p.X; input.Y = (int)p.Y; input.OverDesktop = true;
                Save("hover-sat");
            }
            input.OverDesktop = false;
            s.ViewRadiusKm = 1500; for (int i = 0; i < 200; i++) scene.Render(surf.Canvas, null, W, H, primary, work, 1f, DateTime.UtcNow, 0.05f);
            Thread.Sleep(5000); Save("zoomed-out");

            log.Add($"{name}: {flights.Count} aircraft, {sats.Total} satellites loaded, {sats.States.Length} near view, sat data {sats.DataGenerated:u}, cloud {s.CloudCover:P0}, status '{sats.Status}', flights online {flights.Online}");
            cts.Cancel();
        }
        File.WriteAllLines(Path.Combine(outDir, "result.txt"), log);
    }
}
