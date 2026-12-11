using Microsoft.Win32;

namespace SkyWallpaper;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--net-test") { NetTest.Run(args[1]); return; }
        if (args.Length >= 2 && args[0] == "--render-test")
        {
            Directory.CreateDirectory(args[1]);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => File.AppendAllText(Path.Combine(args[1], "error.txt"), "Unhandled: " + e.ExceptionObject + Environment.NewLine);
            try { RenderTest.Run(args[1]); }
            catch (Exception e) { File.AppendAllText(Path.Combine(args[1], "error.txt"), e + Environment.NewLine); }
            return;
        }
        using var mutex = new Mutex(true, "SkyWallpaper.SingleInstance", out bool first);
        if (!first) return;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => RenderLoop.Log("UI error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => RenderLoop.Log("Fatal: " + e.ExceptionObject);
        try { Application.Run(new App()); }
        catch (Exception e) { RenderLoop.Log("Fatal: " + e); }
    }
}

/// <summary>Owns the window, services, tray icon and render thread.</summary>
internal sealed class App : ApplicationContext
{
    private readonly Settings _s = Settings.Load();
    private readonly CancellationTokenSource _cts = new();
    private readonly WallpaperWindow _win = new();
    private readonly Input _input = new();
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 750 };
    private readonly ShellWatcher _shell;
    private readonly Scene _scene;
    private readonly RenderLoop _render;
    private readonly FlightService _flights;
    private readonly SatelliteService _sats;
    private readonly WeatherService _weather;
    private readonly LocationService _location;
    private bool _userPaused, _covered;
    private SettingsForm _settingsForm;
    private ToolStripMenuItem _pauseItem, _startupItem;

    public App()
    {
        Scene scene = null;
        Func<View?> view = () => scene?.CurrentView;
        Func<bool> paused = () => _userPaused || _covered;
        _flights = new FlightService(_s, view, paused);
        _sats = new SatelliteService(_s, view, paused);
        _weather = new WeatherService(_s);
        _location = new LocationService(_s, _weather);
        _scene = scene = new Scene(Basemap.LoadEmbedded(), _s, _flights, _sats, _location, _input);

        _win.Show();
        _win.Embed();
        _render = new RenderLoop(_win, _scene, _s);
        UpdateGeometry();
        _render.Start();

        _flights.Start(_cts.Token);
        _sats.Start(_cts.Token);
        _weather.Start(_cts.Token);
        _location.StartOnUiThread(_cts.Token);
        _input.Install(() => _win.Virtual);

        _tray = new NotifyIcon
        {
            Icon = LoadIcon(), Text = "Sky Wallpaper", Visible = true,
            ContextMenuStrip = BuildMenu(),
        };
        _tray.DoubleClick += (_, _) => ShowSettings();

        _shell = new ShellWatcher(Reembed);
        SystemEvents.DisplaySettingsChanged += (_, _) => Reembed();

        _uiTimer.Tick += (_, _) =>
        {
            _covered = _s.PauseWhenCovered && Coverage.PrimaryCovered();
            _render.Paused = _userPaused || _covered;
        };
        _uiTimer.Start();

        ApplyStartup();
    }

    private static Icon LoadIcon()
    {
        using var s = typeof(App).Assembly.GetManifestResourceStream("app.ico");
        return s != null ? new Icon(s) : SystemIcons.Application;
    }

    private ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add(new ToolStripMenuItem("Sky Wallpaper") { Enabled = false });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Settings…", null, (_, _) => ShowSettings());
        m.Items.Add("Refresh data now", null, (_, _) => { _sats.ForceRefresh = true; _weather.ForceRefresh = true; });
        _pauseItem = new ToolStripMenuItem("Pause", null, (_, _) => { _userPaused = !_userPaused; _pauseItem.Text = _userPaused ? "Resume" : "Pause"; _render.Paused = _userPaused || _covered; });
        m.Items.Add(_pauseItem);
        _startupItem = new ToolStripMenuItem("Start with Windows", null, (_, _) => { _s.StartWithWindows = !_s.StartWithWindows; _s.Save(); ApplyStartup(); }) { Checked = _s.StartWithWindows };
        m.Items.Add(_startupItem);
        m.Items.Add("Open log folder", null, (_, _) => { Directory.CreateDirectory(Settings.CacheDir); System.Diagnostics.Process.Start("explorer.exe", Settings.CacheDir); });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Exit", null, (_, _) => ExitThreadCore());
        m.Opening += (_, _) => m.Items[0].Text = $"Sky Wallpaper — {_render.Mode}, {_render.Fps:0} fps";
        return m;
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false }) { _settingsForm.Activate(); return; }
        bool gpuBefore = _s.GpuRendering;
        _settingsForm = new SettingsForm(_s);
        _settingsForm.Saved += () =>
        {
            _s.Save();
            if (_s.GpuRendering != gpuBefore) { _render.ResetRequested = true; gpuBefore = _s.GpuRendering; }
            _startupItem.Checked = _s.StartWithWindows;
            ApplyStartup();
            _weather.ForceRefresh = true;
        };
        _settingsForm.Show();
    }

    private void ApplyStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (_s.StartWithWindows) key?.SetValue("SkyWallpaper", $"\"{Environment.ProcessPath}\"");
            else key?.DeleteValue("SkyWallpaper", false);
        }
        catch (Exception e) { RenderLoop.Log("Startup setting failed: " + e.Message); }
    }

    private void Reembed()
    {
        try
        {
            _win.Embed();
            UpdateGeometry();
        }
        catch (Exception e) { RenderLoop.Log("Re-embed failed: " + e.Message); }
    }

    private void UpdateGeometry()
    {
        var v = _win.Virtual;
        var p = Screen.PrimaryScreen;
        _render.Primary = new Rectangle(p.Bounds.X - v.X, p.Bounds.Y - v.Y, p.Bounds.Width, p.Bounds.Height);
        _render.Work = new Rectangle(p.WorkingArea.X - v.X, p.WorkingArea.Y - v.Y, p.WorkingArea.Width, p.WorkingArea.Height);
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        _render.Ui = Math.Max(1f, g.DpiX / 96f);
    }

    protected override void ExitThreadCore()
    {
        _uiTimer.Stop();
        _cts.Cancel();
        _input.Dispose();
        _render.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _s.Save();
        _win.Detach();
        _win.Dispose();
        _shell.DestroyHandle();
        base.ExitThreadCore();
    }
}

/// <summary>Hidden top-level window that hears when Explorer restarts, so the wallpaper can re-attach.</summary>
internal sealed class ShellWatcher : NativeWindow
{
    private readonly uint _taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
    private readonly Action _onRestart;
    public ShellWatcher(Action onRestart) { _onRestart = onRestart; CreateHandle(new CreateParams()); }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == (int)_taskbarCreated) _onRestart();
        base.WndProc(ref m);
    }
}
