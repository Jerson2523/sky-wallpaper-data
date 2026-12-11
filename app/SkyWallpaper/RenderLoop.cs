using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;
using static SkyWallpaper.Native;

namespace SkyWallpaper;

/// <summary>
/// Dedicated render thread. Draws with the GPU (OpenGL through Skia) and falls back to CPU drawing if
/// OpenGL isn't available. Frame rate is capped (default 180) and synced to the monitor when VSync is on.
/// Stops drawing completely while the desktop is covered.
/// </summary>
internal sealed class RenderLoop
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate bool SwapIntervalFn(int interval);

    private readonly WallpaperWindow _win;
    private readonly Scene _scene;
    private readonly Settings _s;
    private readonly IntPtr _hwnd;
    private Thread _thread;
    private volatile bool _stop;
    public volatile bool Paused;
    public volatile bool ResetRequested;
    public string Mode { get; private set; } = "starting";
    public double Fps { get; private set; }

    public Rectangle Primary, Work; // in window coordinates, set by the UI thread
    public float Ui = 1;

    public RenderLoop(WallpaperWindow win, Scene scene, Settings s)
    {
        _win = win; _scene = scene; _s = s; _hwnd = win.Handle;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop() { _stop = true; _thread?.Join(2000); }

    private void Run()
    {
        timeBeginPeriod(1);
        try
        {
            while (!_stop)
            {
                ResetRequested = false;
                bool ok = _s.GpuRendering && RunGpu();
                if (!ok && !_stop) RunCpu();
            }
        }
        finally { timeEndPeriod(1); }
    }

    // ------------------------------------------------------------------ GPU

    private bool RunGpu()
    {
        IntPtr dc = IntPtr.Zero, ctx = IntPtr.Zero;
        GRContext gr = null; GRGlInterface gl = null;
        try
        {
            dc = GetDC(_hwnd);
            var pfd = new PIXELFORMATDESCRIPTOR
            {
                nSize = (ushort)Marshal.SizeOf<PIXELFORMATDESCRIPTOR>(), nVersion = 1,
                dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER | PFD_SUPPORT_COMPOSITION,
                iPixelType = 0, cColorBits = 32, cAlphaBits = 8, cDepthBits = 24, cStencilBits = 8,
            };
            int fmt = ChoosePixelFormat(dc, ref pfd);
            if (fmt == 0 || !SetPixelFormat(dc, fmt, ref pfd)) return false;
            ctx = wglCreateContext(dc);
            if (ctx == IntPtr.Zero || !wglMakeCurrent(dc, ctx)) return false;
            gl = GRGlInterface.Create();
            if (gl == null) return false;
            gr = GRContext.CreateGl(gl);
            if (gr == null) return false;
            gr.SetResourceCacheLimit(192L * 1024 * 1024);

            var swapPtr = wglGetProcAddress("wglSwapIntervalEXT");
            var swap = swapPtr != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<SwapIntervalFn>(swapPtr) : null;
            bool vsyncApplied = !_s.VSync;
            swap?.Invoke(_s.VSync ? 1 : 0);
            Mode = "GPU (OpenGL)";

            GRBackendRenderTarget rt = null; SKSurface surface = null;
            int w = 0, h = 0;
            try
            {
                FrameLoop((now, dt) =>
                {
                    if (vsyncApplied != !_s.VSync) { swap?.Invoke(_s.VSync ? 1 : 0); vsyncApplied = !_s.VSync; }
                    GetClientRect(_hwnd, out var r);
                    int cw = Math.Max(1, r.Right - r.Left), ch = Math.Max(1, r.Bottom - r.Top);
                    if (surface == null || cw != w || ch != h)
                    {
                        surface?.Dispose(); rt?.Dispose();
                        w = cw; h = ch;
                        rt = new GRBackendRenderTarget(w, h, 0, 8, new GRGlFramebufferInfo(0, 0x8058 /* GL_RGBA8 */));
                        surface = SKSurface.Create(gr, rt, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888);
                        if (surface == null) throw new InvalidOperationException("Could not create GPU surface");
                    }
                    _scene.Render(surface.Canvas, gr, w, h, Primary, Work, Ui, now, dt);
                    surface.Canvas.Flush();
                    gr.Flush();
                    SwapBuffers(dc);
                });
            }
            finally { surface?.Dispose(); rt?.Dispose(); }
            return true;
        }
        catch (Exception e)
        {
            Log("GPU renderer failed, switching to CPU: " + e.Message);
            return false;
        }
        finally
        {
            gr?.Dispose(); gl?.Dispose();
            if (ctx != IntPtr.Zero) { wglMakeCurrent(IntPtr.Zero, IntPtr.Zero); wglDeleteContext(ctx); }
            if (dc != IntPtr.Zero) ReleaseDC(_hwnd, dc);
        }
    }

    // ------------------------------------------------------------------ CPU fallback

    private void RunCpu()
    {
        Mode = "CPU";
        SKSurface surface = null; int w = 0, h = 0;
        try
        {
            FrameLoop((now, dt) =>
            {
                GetClientRect(_hwnd, out var r);
                int cw = Math.Max(1, r.Right - r.Left), ch = Math.Max(1, r.Bottom - r.Top);
                if (surface == null || cw != w || ch != h)
                {
                    surface?.Dispose();
                    w = cw; h = ch;
                    surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
                }
                _scene.Render(surface.Canvas, null, w, h, Primary, Work, Ui, now, dt);
                surface.Canvas.Flush();
                using var pm = surface.PeekPixels();
                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32,
                };
                IntPtr dc = GetDC(_hwnd);
                SetDIBitsToDevice(dc, 0, 0, (uint)w, (uint)h, 0, 0, 0, (uint)h, pm.GetPixels(), ref bmi, 0);
                ReleaseDC(_hwnd, dc);
            }, maxFps: 60);
        }
        catch (Exception e) { Log("CPU renderer error: " + e.Message); Thread.Sleep(1000); }
        finally { surface?.Dispose(); }
    }

    // ------------------------------------------------------------------ pacing

    private void FrameLoop(Action<DateTime, float> frame, int maxFps = 1000)
    {
        var sw = Stopwatch.StartNew();
        double last = sw.Elapsed.TotalSeconds, next = last;
        int frames = 0; double fpsT = last;
        while (!_stop && !ResetRequested)
        {
            if (Paused) { Thread.Sleep(150); last = sw.Elapsed.TotalSeconds; next = last; continue; }
            double t = sw.Elapsed.TotalSeconds;
            float dt = (float)Math.Clamp(t - last, 0, 0.1);
            last = t;
            frame(DateTime.UtcNow, dt);

            frames++;
            if (t - fpsT >= 1) { Fps = frames / (t - fpsT); frames = 0; fpsT = t; }

            int cap = Math.Clamp(Math.Min(_s.FpsCap, maxFps), 10, 1000);
            next = Math.Max(next + 1.0 / cap, sw.Elapsed.TotalSeconds - 0.05);
            double remaining;
            while ((remaining = next - sw.Elapsed.TotalSeconds) > 0)
            {
                if (remaining > 0.002) Thread.Sleep(1);
                else Thread.SpinWait(40);
            }
        }
    }

    public static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Settings.CacheDir);
            File.AppendAllText(Path.Combine(Settings.CacheDir, "log.txt"), $"{DateTime.Now:u} {msg}{Environment.NewLine}");
        }
        catch { }
    }
}
