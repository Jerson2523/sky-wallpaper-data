using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static SkyWallpaper.Native;

namespace SkyWallpaper;

/// <summary>
/// Windows doesn't send mouse input to the wallpaper layer, so we watch the mouse globally and only react
/// when the cursor is over bare desktop. Nothing is recorded or blocked; every event is passed straight on.
/// </summary>
internal sealed class Input : IDisposable
{
    public volatile int X = -1, Y = -1;
    public volatile bool OverDesktop;
    public readonly ConcurrentQueue<Point> Clicks = new();
    private int _wheel;
    private IntPtr _hook;
    private LowLevelMouseProc _proc; // keep alive
    private Func<Rectangle> _virtual;
    private long _lastCheck;
    private bool _lastResult;

    public int TakeWheel() => Interlocked.Exchange(ref _wheel, 0);

    public void Install(Func<Rectangle> virtualRect)
    {
        _virtual = virtualRect;
        _proc = Hook;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
    }

    private bool IsDesktopAt(POINT pt, bool force)
    {
        long now = Stopwatch.GetTimestamp();
        if (!force && (now - _lastCheck) * 1000 / Stopwatch.Frequency < 15) return _lastResult;
        _lastCheck = now;
        var root = GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */);
        var cls = ClassOf(root);
        _lastResult = cls is "Progman" or "WorkerW";
        return _lastResult;
    }

    private IntPtr Hook(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            try
            {
                var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
                var v = _virtual();
                int msg = (int)w;
                if (msg == WM_MOUSEMOVE)
                {
                    X = m.pt.X - v.Left; Y = m.pt.Y - v.Top;
                    OverDesktop = IsDesktopAt(m.pt, false);
                }
                else if (msg == WM_LBUTTONUP)
                {
                    if (IsDesktopAt(m.pt, true)) Clicks.Enqueue(new Point(m.pt.X - v.Left, m.pt.Y - v.Top));
                }
                else if (msg == WM_MOUSEWHEEL)
                {
                    if (IsDesktopAt(m.pt, true)) Interlocked.Add(ref _wheel, (short)(m.mouseData >> 16));
                }
            }
            catch { }
        }
        return CallNextHookEx(_hook, code, w, l);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}

/// <summary>Detects when the desktop is hidden (maximized or fullscreen window on the main monitor) so we can stop drawing.</summary>
internal static class Coverage
{
    public static bool PrimaryCovered()
    {
        var primary = Screen.PrimaryScreen.Bounds;
        var primaryMon = MonitorFromPoint(new POINT { X = primary.Left + primary.Width / 2, Y = primary.Top + primary.Height / 2 }, 1);
        uint self = (uint)Environment.ProcessId;
        bool covered = false;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h) || IsCloaked(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == self) return true;
            long ex = (long)GetWindowLongPtr(h, GWL_EXSTYLE);
            if ((ex & (WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0) return true;
            if (IsShellClass(ClassOf(h))) return true;
            if (MonitorFromWindow(h, 0) != primaryMon) return true;
            GetWindowRect(h, out var r);
            bool fullscreen = r.Left <= primary.Left && r.Top <= primary.Top && r.Right >= primary.Right && r.Bottom >= primary.Bottom;
            if (fullscreen || IsZoomed(h)) { covered = true; return false; }
            return true;
        }, IntPtr.Zero);
        return covered;
    }
}
