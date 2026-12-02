using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;

namespace ScreenFlow.App.Services.Capture;

/// <summary>
/// Fallback 2: GDI BitBlt capture engine for legacy hardware, VMs, and RDP sessions.
/// </summary>
public sealed class GdiCaptureEngine : ICaptureEngine
{
    public string EngineName => "GDI (BitBlt)";
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }

    public event EventHandler<CapturedFrameEventArgs>? FrameArrived;

    private CaptureMode _mode;
    private CaptureRegion _region = new(0, 0, 1280, 720);
    private WindowInfo? _window;
    private int _targetFps = 30;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _isPaused;
    private readonly object _regionLock = new();

    public void Initialize(CaptureMode mode, MonitorInfo? monitor, CaptureRegion? region, WindowInfo? window, int targetFps)
    {
        _mode = mode;
        _window = window;
        _targetFps = Math.Clamp(targetFps, 1, 240);

        if (mode == CaptureMode.Region && region != null)
        {
            _region = region.NormalizeEven();
        }
        else if (mode == CaptureMode.Window && window != null)
        {
            if (NativeMethods.DwmGetWindowAttribute(window.Hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT rect, Marshal.SizeOf<NativeMethods.RECT>()) != 0)
            {
                NativeMethods.GetWindowRect(window.Hwnd, out rect);
            }
            _region = new CaptureRegion(rect.Left, rect.Top, rect.Width, rect.Height).NormalizeEven();
        }
        else if (monitor != null)
        {
            _region = new CaptureRegion(monitor.X, monitor.Y, monitor.Width, monitor.Height).NormalizeEven();
        }
        else
        {
            var bounds = DpiHelper.GetVirtualScreenBounds();
            _region = bounds.NormalizeEven();
        }

        FrameWidth = _region.Width;
        FrameHeight = _region.Height;
    }

    public void Start()
    {
        _isPaused = false;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => CaptureLoop(_cts.Token));
    }

    public void Pause() => _isPaused = true;
    public void Resume() => _isPaused = false;

    public void Stop()
    {
        _cts?.Cancel();
        try { _loopTask?.Wait(1500); } catch { }
        _cts?.Dispose();
        _cts = null;
    }

    public void UpdateRegion(CaptureRegion newRegion)
    {
        lock (_regionLock)
        {
            var norm = newRegion.NormalizeEven();
            _region = new CaptureRegion(norm.X, norm.Y, Math.Max(16, norm.Width), Math.Max(16, norm.Height));
        }
    }

    public byte[]? CaptureSingleFrame(out int width, out int height)
    {
        CaptureRegion reg;
        lock (_regionLock)
        {
            reg = _region;
        }

        width = reg.Width;
        height = reg.Height;
        return GrabScreenBgra(reg.X, reg.Y, width, height, drawCursor: true);
    }

    private void CaptureLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double frameIntervalMs = 1000.0 / _targetFps;
        long frameIndex = 0;

        while (!ct.IsCancellationRequested)
        {
            if (_isPaused)
            {
                Thread.Sleep(20);
                sw.Restart();
                frameIndex = 0;
                continue;
            }

            CaptureRegion reg;
            lock (_regionLock)
            {
                if (_mode == CaptureMode.Window && _window != null)
                {
                    if (NativeMethods.GetWindowRect(_window.Hwnd, out NativeMethods.RECT rect))
                    {
                        reg = new CaptureRegion(rect.Left, rect.Top, FrameWidth, FrameHeight);
                    }
                    else
                    {
                        reg = _region;
                    }
                }
                else
                {
                    reg = _region;
                }
            }

            var data = GrabScreenBgra(reg.X, reg.Y, reg.Width, reg.Height, drawCursor: true);
            if (data != null)
            {
                if (reg.Width != FrameWidth || reg.Height != FrameHeight)
                {
                    data = BgraFrameScaler.FitToFrame(data, reg.Width, reg.Height, reg.Width * 4, FrameWidth, FrameHeight);
                }
                FrameArrived?.Invoke(this, new CapturedFrameEventArgs
                {
                    BgraData = data,
                    Width = FrameWidth,
                    Height = FrameHeight,
                    Stride = FrameWidth * 4
                });
            }

            frameIndex++;
            double nextTimeMs = frameIndex * frameIntervalMs;
            double sleepMs = nextTimeMs - sw.Elapsed.TotalMilliseconds;
            if (sleepMs > 1)
            {
                Thread.Sleep((int)sleepMs);
            }
        }
    }

    private static byte[]? GrabScreenBgra(int x, int y, int width, int height, bool drawCursor)
    {
        nint hdcScreen = NativeMethods.GetDC(nint.Zero);
        if (hdcScreen == nint.Zero) return null;

        nint hdcMem = nint.Zero;
        nint hBitmap = nint.Zero;
        nint hOld = nint.Zero;

        try
        {
            hdcMem = NativeMethods.CreateCompatibleDC(hdcScreen);
            hBitmap = NativeMethods.CreateCompatibleBitmap(hdcScreen, width, height);
            hOld = NativeMethods.SelectObject(hdcMem, hBitmap);

            NativeMethods.BitBlt(hdcMem, 0, 0, width, height, hdcScreen, x, y,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);

            if (drawCursor)
            {
                var ci = new NativeMethods.CURSORINFO { cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>() };
                if (NativeMethods.GetCursorInfo(ref ci) && (ci.flags & 1) != 0)
                {
                    int hotspotX = 0, hotspotY = 0;
                    if (NativeMethods.GetIconInfo(ci.hCursor, out var iconInfo))
                    {
                        hotspotX = iconInfo.xHotspot;
                        hotspotY = iconInfo.yHotspot;
                        if (iconInfo.hbmMask != nint.Zero) NativeMethods.DeleteObject(iconInfo.hbmMask);
                        if (iconInfo.hbmColor != nint.Zero) NativeMethods.DeleteObject(iconInfo.hbmColor);
                    }

                    int cx = ci.ptScreenPos.X - x - hotspotX;
                    int cy = ci.ptScreenPos.Y - y - hotspotY;
                    if (cx >= -64 && cy >= -64 && cx <= width + 64 && cy <= height + 64)
                    {
                        NativeMethods.DrawIconEx(hdcMem, cx, cy, ci.hCursor, 0, 0, 0, nint.Zero, 0x0003);
                    }
                }
            }

            using var bmp = System.Drawing.Image.FromHbitmap(hBitmap);
            var bmpData = bmp.LockBits(
                new System.Drawing.Rectangle(0, 0, width, height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);

            try
            {
                int bytes = width * height * 4;
                byte[] buffer = new byte[bytes];
                int srcStride = bmpData.Stride;
                int dstStride = width * 4;

                if (srcStride == dstStride)
                {
                    Marshal.Copy(bmpData.Scan0, buffer, 0, bytes);
                }
                else
                {
                    for (int row = 0; row < height; row++)
                    {
                        Marshal.Copy(bmpData.Scan0 + row * srcStride, buffer, row * dstStride, dstStride);
                    }
                }

                return buffer;
            }
            finally
            {
                bmp.UnlockBits(bmpData);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hOld != nint.Zero) NativeMethods.SelectObject(hdcMem, hOld);
            if (hBitmap != nint.Zero) NativeMethods.DeleteObject(hBitmap);
            if (hdcMem != nint.Zero) NativeMethods.DeleteDC(hdcMem);
            NativeMethods.ReleaseDC(nint.Zero, hdcScreen);
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
