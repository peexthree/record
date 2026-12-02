using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenFlow.App.Interop;
using ScreenFlow.App.Models;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace ScreenFlow.App.Services.Capture;

/// <summary>
/// Primary capture engine: Windows.Graphics.Capture (WGC).
/// Supports occluded window capture, multi-monitor DPI, and region cropping.
/// </summary>
public sealed class WgcCaptureEngine : ICaptureEngine
{
    private static readonly Guid GraphicsCaptureItemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid ID3D11Texture2DGuid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    public string EngineName => "Windows.Graphics.Capture (WGC)";
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }
    public bool CaptureCursor { get; set; } = true;

    public event EventHandler<CapturedFrameEventArgs>? FrameArrived;

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _stagingTexture;

    private int _sourceX;
    private int _sourceY;
    private int _sourceWidth;
    private int _sourceHeight;
    private int _cropX;
    private int _cropY;
    private int _cropW;
    private int _cropH;
    private int _stagingW;
    private int _stagingH;
    private int _targetFps = 30;

    private readonly object _frameLock = new();
    private readonly object _regionLock = new();
    private byte[]? _latestFrame;

    private CancellationTokenSource? _cts;
    private Task? _paceTask;
    private volatile bool _isPaused;

    public void Initialize(CaptureMode mode, MonitorInfo? monitor, CaptureRegion? region, WindowInfo? window, int targetFps)
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported on this OS.");
        }

        _targetFps = Math.Clamp(targetFps, 1, 240);

        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
            out _d3dDevice,
            out _d3dContext).CheckError();

        using var dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
        uint hr = NativeMethods.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out nint pWinrtDevice);
        if (hr != 0)
        {
            Marshal.ThrowExceptionForHR((int)hr);
        }
        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(pWinrtDevice);
        Marshal.Release(pWinrtDevice);

        var interop = GraphicsCaptureItem.As<NativeMethods.IGraphicsCaptureItemInterop>();
        Guid itemGuid = GraphicsCaptureItemGuid;

        if (mode == CaptureMode.Window && window != null)
        {
            nint pItem = interop.CreateForWindow(window.Hwnd, ref itemGuid);
            _captureItem = MarshalInterface<GraphicsCaptureItem>.FromAbi(pItem);
            Marshal.Release(pItem);
        }
        else
        {
            var monitors = DpiHelper.GetMonitors();
            MonitorInfo targetMonitor = monitor ?? monitors.First();

            // In Region mode, automatically pick the monitor containing the center of the region
            if (mode == CaptureMode.Region && region != null)
            {
                int cx = region.X + region.Width / 2;
                int cy = region.Y + region.Height / 2;
                targetMonitor = monitors.FirstOrDefault(m =>
                    cx >= m.X && cx < m.X + m.Width && cy >= m.Y && cy < m.Y + m.Height) ?? targetMonitor;
            }

            _sourceX = targetMonitor.X;
            _sourceY = targetMonitor.Y;

            nint pItem = interop.CreateForMonitor(targetMonitor.HMonitor, ref itemGuid);
            _captureItem = MarshalInterface<GraphicsCaptureItem>.FromAbi(pItem);
            Marshal.Release(pItem);
        }

        _sourceWidth = _captureItem.Size.Width;
        _sourceHeight = _captureItem.Size.Height;

        if (mode == CaptureMode.Region && region != null)
        {
            var norm = region.NormalizeEven();
            _cropX = Math.Clamp(norm.X - _sourceX, 0, Math.Max(0, _sourceWidth - norm.Width));
            _cropY = Math.Clamp(norm.Y - _sourceY, 0, Math.Max(0, _sourceHeight - norm.Height));
            FrameWidth = Math.Min(norm.Width, _sourceWidth) & ~1;
            FrameHeight = Math.Min(norm.Height, _sourceHeight) & ~1;
        }
        else
        {
            _cropX = 0;
            _cropY = 0;
            FrameWidth = Math.Max(16, _sourceWidth & ~1);
            FrameHeight = Math.Max(16, _sourceHeight & ~1);
        }

        _cropW = FrameWidth;
        _cropH = FrameHeight;
        _stagingW = FrameWidth;
        _stagingH = FrameHeight;
        _stagingTexture = CreateStagingTexture(FrameWidth, FrameHeight);

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _captureItem.Size);

        _framePool.FrameArrived += OnWgcFrameArrived;
        _session = _framePool.CreateCaptureSession(_captureItem);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _session.IsCursorCaptureEnabled = CaptureCursor;
        }
    }

    public void Start()
    {
        _isPaused = false;
        if (_session != null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _session.IsCursorCaptureEnabled = CaptureCursor;
        }
        _session?.StartCapture();
        _cts = new CancellationTokenSource();
        _paceTask = Task.Run(() => PacingLoop(_cts.Token));
    }

    public void Pause() => _isPaused = true;
    public void Resume() => _isPaused = false;

    public void Stop()
    {
        _cts?.Cancel();
        try { _paceTask?.Wait(1500); } catch { }
        _cts?.Dispose();
        _cts = null;

        if (_framePool != null)
        {
            _framePool.FrameArrived -= OnWgcFrameArrived;
        }
        _session?.Dispose();
        _session = null;
        _framePool?.Dispose();
        _framePool = null;
    }

    private ID3D11Texture2D CreateStagingTexture(int w, int h)
    {
        var stagingDesc = new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read
        };
        return _d3dDevice!.CreateTexture2D(stagingDesc);
    }

    public void UpdateRegion(CaptureRegion newRegion)
    {
        lock (_regionLock)
        {
            var norm = newRegion.NormalizeEven();
            _cropW = Math.Clamp(norm.Width, 16, _sourceWidth) & ~1;
            _cropH = Math.Clamp(norm.Height, 16, _sourceHeight) & ~1;
            _cropX = Math.Clamp(norm.X - _sourceX, 0, Math.Max(0, _sourceWidth - _cropW));
            _cropY = Math.Clamp(norm.Y - _sourceY, 0, Math.Max(0, _sourceHeight - _cropH));
        }
    }

    public byte[]? CaptureSingleFrame(out int width, out int height)
    {
        width = FrameWidth;
        height = FrameHeight;

        _session?.StartCapture();
        for (int i = 0; i < 30; i++)
        {
            lock (_frameLock)
            {
                if (_latestFrame != null)
                    return _latestFrame;
            }
            Thread.Sleep(15);
        }
        return null;
    }

    private void OnWgcFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame == null || _d3dContext == null || _stagingTexture == null)
            return;

        if (_isPaused)
            return;

        try
        {
            var access = frame.Surface.As<NativeMethods.IDirect3DDxgiInterfaceAccess>();
            Guid texGuid = ID3D11Texture2DGuid;
            nint pTex = access.GetInterface(ref texGuid);
            using var srcTex = new ID3D11Texture2D(pTex);

            int cx, cy, cw, ch;
            lock (_regionLock)
            {
                cx = _cropX;
                cy = _cropY;
                cw = _cropW;
                ch = _cropH;
            }

            if (cw != _stagingW || ch != _stagingH)
            {
                _stagingTexture.Dispose();
                _stagingTexture = CreateStagingTexture(cw, ch);
                _stagingW = cw;
                _stagingH = ch;
            }

            var desc = srcTex.Description;
            int copyW = Math.Min(cw, (int)desc.Width - cx);
            int copyH = Math.Min(ch, (int)desc.Height - cy);
            if (copyW <= 0 || copyH <= 0) return;

            var srcBox = new Box(cx, cy, 0, cx + copyW, cy + copyH, 1);
            _d3dContext.CopySubresourceRegion(_stagingTexture, 0, 0, 0, 0, srcTex, 0, srcBox);

            var mapped = _d3dContext.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int bytes = cw * ch * 4;
                byte[] buffer = new byte[bytes];
                int dstStride = cw * 4;

                if (copyW == cw && copyH == ch && mapped.RowPitch == dstStride)
                {
                    Marshal.Copy(mapped.DataPointer, buffer, 0, bytes);
                }
                else
                {
                    int rowBytes = copyW * 4;
                    for (int row = 0; row < copyH; row++)
                    {
                        Marshal.Copy(mapped.DataPointer + row * (int)mapped.RowPitch, buffer, row * dstStride, rowBytes);
                    }
                }

                if (cw != FrameWidth || ch != FrameHeight)
                {
                    buffer = BgraFrameScaler.FitToFrame(buffer, cw, ch, dstStride, FrameWidth, FrameHeight);
                }

                lock (_frameLock)
                {
                    _latestFrame = buffer;
                }
            }
            finally
            {
                _d3dContext.Unmap(_stagingTexture, 0);
            }
        }
        catch
        {
            // Ignore transient frame errors (e.g., during window resize/minimize)
        }
    }

    private void PacingLoop(CancellationToken ct)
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

            byte[]? frameCopy;
            lock (_frameLock)
            {
                frameCopy = _latestFrame;
            }

            if (frameCopy != null)
            {
                FrameArrived?.Invoke(this, new CapturedFrameEventArgs
                {
                    BgraData = frameCopy,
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

    public void Dispose()
    {
        Stop();
        _stagingTexture?.Dispose();
        _d3dContext?.Dispose();
        _d3dDevice?.Dispose();
    }
}
