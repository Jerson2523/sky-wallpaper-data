using System.Globalization;

namespace SkyWallpaper;

internal sealed class SettingsForm : Form
{
    public event Action Saved;
    private readonly Settings _s;

    public SettingsForm(Settings s)
    {
        _s = s;
        Text = "Sky Wallpaper — Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = new Font("Segoe UI", 9.5f);
        using (var st = typeof(SettingsForm).Assembly.GetManifestResourceStream("app.ico")) if (st != null) Icon = new Icon(st);

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        void Row(string label, Control c)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 12, 3) });
            c.Margin = new Padding(3, 4, 3, 3);
            grid.Controls.Add(c);
        }
        void Header(string text)
        {
            var l = new Label { Text = text, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 12, 3, 2) };
            grid.Controls.Add(l); grid.SetColumnSpan(l, 2);
        }

        Header("Location");
        var useWin = new RadioButton { Text = "Windows Location (updates as you travel)", AutoSize = true, Checked = !s.UseManualLocation };
        var useMan = new RadioButton { Text = "Fixed place:", AutoSize = true, Checked = s.UseManualLocation };
        var lat = new TextBox { Width = 110, Text = s.ManualLat.ToString("0.####", CultureInfo.InvariantCulture) };
        var lon = new TextBox { Width = 110, Text = s.ManualLon.ToString("0.####", CultureInfo.InvariantCulture) };
        var locPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown };
        var manPanel = new FlowLayoutPanel { AutoSize = true };
        manPanel.Controls.AddRange(new Control[] { useMan, new Label { Text = "lat", AutoSize = true, Margin = new Padding(3, 7, 0, 0) }, lat, new Label { Text = "lon", AutoSize = true, Margin = new Padding(3, 7, 0, 0) }, lon });
        locPanel.Controls.Add(useWin); locPanel.Controls.Add(manPanel);
        useWin.CheckedChanged += (_, _) => { if (useWin.Checked) useMan.Checked = false; };
        useMan.CheckedChanged += (_, _) => { if (useMan.Checked) useWin.Checked = false; };
        grid.Controls.Add(locPanel); grid.SetColumnSpan(locPanel, 2);
        var current = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Text = $"Last known: {s.LastLat:0.###}, {s.LastLon:0.###} ({s.LastLocationSource})" };
        grid.Controls.Add(current); grid.SetColumnSpan(current, 2);

        Header("Map");
        var radius = new NumericUpDown { Minimum = 15, Maximum = 4000, Increment = 25, Value = (decimal)Math.Clamp(s.ViewRadiusKm, 15, 4000), Width = 90 };
        Row("View radius (km)", radius);
        var labels = new CheckBox { Text = "Show labels", AutoSize = true, Checked = s.ShowLabels };
        var clouds = new CheckBox { Text = "Show clouds (live cloud cover)", AutoSize = true, Checked = s.ShowClouds };
        var rings = new CheckBox { Text = "Show distance rings", AutoSize = true, Checked = s.ShowRings };
        Row("", labels); Row("", clouds); Row("", rings);

        Header("What to show");
        var flights = new CheckBox { Text = "Flights", AutoSize = true, Checked = s.ShowFlights };
        var sats = new CheckBox { Text = "Satellites", AutoSize = true, Checked = s.ShowSatellites };
        var starlink = new CheckBox { Text = "Starlink (thousands — turn off to declutter)", AutoSize = true, Checked = s.ShowStarlink };
        var oneweb = new CheckBox { Text = "OneWeb", AutoSize = true, Checked = s.ShowOneWeb };
        var others = new CheckBox { Text = "All other satellites (ISS, GPS, weather…)", AutoSize = true, Checked = s.ShowOtherSats };
        foreach (var c in new Control[] { flights, sats, starlink, oneweb, others }) Row("", c);

        Header("Performance");
        var fps = new NumericUpDown { Minimum = 10, Maximum = 360, Increment = 10, Value = Math.Clamp(s.FpsCap, 10, 360), Width = 90 };
        Row("Frame rate cap (fps)", fps);
        var vsync = new CheckBox { Text = "VSync (match monitor refresh, no tearing)", AutoSize = true, Checked = s.VSync };
        var gpu = new CheckBox { Text = "Use GPU (turn off only if the wallpaper stays black)", AutoSize = true, Checked = s.GpuRendering };
        var pause = new CheckBox { Text = "Pause when a maximized or fullscreen window covers it", AutoSize = true, Checked = s.PauseWhenCovered };
        var startup = new CheckBox { Text = "Start with Windows", AutoSize = true, Checked = s.StartWithWindows };
        foreach (var c in new Control[] { vsync, gpu, pause, startup }) Row("", c);

        var ok = new Button { Text = "Save", AutoSize = true, DialogResult = DialogResult.None };
        var cancel = new Button { Text = "Close", AutoSize = true };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 14, 0, 0) };
        buttons.Controls.Add(cancel); buttons.Controls.Add(ok);
        grid.Controls.Add(buttons); grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);
        AcceptButton = ok; CancelButton = cancel;
        cancel.Click += (_, _) => Close();
        ok.Click += (_, _) =>
        {
            if (useMan.Checked)
            {
                if (!double.TryParse(lat.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var la) || la < -90 || la > 90 ||
                    !double.TryParse(lon.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) || lo < -180 || lo > 180)
                {
                    MessageBox.Show(this, "Latitude must be -90 to 90 and longitude -180 to 180 (e.g. 33.749, -84.388 for Atlanta).", "Sky Wallpaper");
                    return;
                }
                _s.ManualLat = la; _s.ManualLon = lo;
            }
            _s.UseManualLocation = useMan.Checked;
            _s.ViewRadiusKm = (double)radius.Value;
            _s.ShowLabels = labels.Checked; _s.ShowClouds = clouds.Checked; _s.ShowRings = rings.Checked;
            _s.ShowFlights = flights.Checked; _s.ShowSatellites = sats.Checked;
            _s.ShowStarlink = starlink.Checked; _s.ShowOneWeb = oneweb.Checked; _s.ShowOtherSats = others.Checked;
            _s.FpsCap = (int)fps.Value; _s.VSync = vsync.Checked; _s.GpuRendering = gpu.Checked;
            _s.PauseWhenCovered = pause.Checked; _s.StartWithWindows = startup.Checked;
            Saved?.Invoke();
            Close();
        };
    }
}
