using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SkyWallpaper;

/// <summary>SkyWallpaper.exe --net-test &lt;file&gt;: tries the flight servers several ways and writes timings.</summary>
internal static class NetTest
{
    public static void Run(string outFile)
    {
        var lines = new List<string> { $"Network test {DateTime.Now:u}" };
        var urls = new List<(string, string)>
        {
            ("github (control)", "https://github.com/Jerson2523/sky-wallpaper-data/releases/download/data/satellites.json.gz"),
            ("open-meteo (control)", "https://api.open-meteo.com/v1/forecast?latitude=36.19&longitude=-94.54&current=cloud_cover"),
            ("adsb.lol 25nm", "https://api.adsb.lol/v2/point/36.1881/-94.5405/25"),
            ("adsb.lol 160nm", "https://api.adsb.lol/v2/point/36.1881/-94.5405/160"),
            ("airplanes.live 25nm", "https://api.airplanes.live/v2/point/36.1881/-94.5405/25"),
            ("adsbdb route", "https://api.adsbdb.com/v0/callsign/AAL2312"),
        };
        foreach (var host in new[] { "api.adsb.lol", "api.airplanes.live", "github.com" })
        {
            try { lines.Add($"DNS {host}: {string.Join(", ", Dns.GetHostAddresses(host).Select(a => a.ToString()))}"); }
            catch (Exception e) { lines.Add($"DNS {host}: FAILED {e.Message}"); }
        }
        foreach (var ipv4Only in new[] { false, true })
        {
            var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
            if (ipv4Only)
                handler.ConnectCallback = async (ctx, ct) =>
                {
                    var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await s.ConnectAsync(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, ct);
                    return new NetworkStream(s, true);
                };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SkyWallpaper/1.0");
            lines.Add(ipv4Only ? "--- IPv4 only ---" : "--- default (IPv6 allowed) ---");
            foreach (var (name, url) in urls)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    using var r = client.GetAsync(url).GetAwaiter().GetResult();
                    var bytes = r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    lines.Add($"{name}: HTTP {(int)r.StatusCode} {bytes.Length:N0} bytes in {sw.ElapsedMilliseconds} ms");
                }
                catch (Exception e)
                {
                    var inner = e; while (inner.InnerException != null) inner = inner.InnerException;
                    lines.Add($"{name}: FAILED after {sw.ElapsedMilliseconds} ms — {e.GetType().Name}: {e.Message} | root: {inner.GetType().Name}: {inner.Message}");
                }
                File.WriteAllLines(outFile, lines);
            }
        }
        lines.Add("done");
        File.WriteAllLines(outFile, lines);
    }
}
