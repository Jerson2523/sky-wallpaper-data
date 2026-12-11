using static SkyWallpaper.Native;

namespace SkyWallpaper;

/// <summary>A borderless window parked behind the desktop icons, spanning every monitor.</summary>
internal sealed class WallpaperWindow : Form
{
    public IntPtr ShellParent { get; private set; }
    public Rectangle Virtual { get; private set; }

    public WallpaperWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        Text = "SkyWallpaper";
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20; // CS_OWNDC, needed for OpenGL
            cp.ExStyle |= (int)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    /// <summary>Attach behind the desktop icons. Safe to call again after Explorer restarts or displays change.</summary>
    public bool Embed()
    {
        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return false;
        SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);
        SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

        IntPtr workerw = IntPtr.Zero;
        EnumWindows((top, _) =>
        {
            if (FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                workerw = FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
            return true;
        }, IntPtr.Zero);

        var h = Handle;
        var style = (long)GetWindowLongPtr(h, GWL_STYLE);
        style = (style & ~(long)WS_POPUP) | WS_CHILD | WS_VISIBLE;
        SetWindowLongPtr(h, GWL_STYLE, new IntPtr(style));

        Virtual = SystemInformation.VirtualScreen;
        if (workerw != IntPtr.Zero)
        {
            // Classic layout (Windows 10 / 11 before 24H2): WorkerW is a top-level window behind the icons.
            SetParent(h, workerw);
            ShellParent = workerw;
            Place(workerw, IntPtr.Zero, SWP_NOZORDER);
        }
        else
        {
            // Windows 11 24H2+: WorkerW became a child of Progman. Sit between the icons and WorkerW.
            var defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            var innerWorker = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            var ex = (long)GetWindowLongPtr(h, GWL_EXSTYLE) | WS_EX_LAYERED;
            SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr(ex));
            SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
            SetParent(h, progman);
            ShellParent = progman;
            Place(progman, defView, 0);
            if (innerWorker != IntPtr.Zero)
                SetWindowPos(innerWorker, h, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        return true;
    }

    private void Place(IntPtr parent, IntPtr insertAfter, uint extra)
    {
        var p = new POINT { X = Virtual.Left, Y = Virtual.Top };
        ScreenToClient(parent, ref p);
        SetWindowPos(Handle, insertAfter, p.X, p.Y, Virtual.Width, Virtual.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW | extra);
    }

    public void Detach()
    {
        try
        {
            SetParent(Handle, IntPtr.Zero);
            Hide();
            // Re-apply the user's own wallpaper so Windows repaints it.
            var sb = new System.Text.StringBuilder(520);
            if (SystemParametersInfoGet(0x0073 /* SPI_GETDESKWALLPAPER */, (uint)sb.Capacity, sb, 0) && sb.Length > 0)
                SystemParametersInfo(0x0014 /* SPI_SETDESKWALLPAPER */, 0, sb.ToString(), 0);
        }
        catch { }
    }
}
