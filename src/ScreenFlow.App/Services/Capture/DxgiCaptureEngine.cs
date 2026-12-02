using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenFlow.App.Models;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ScreenFlow.App.Services.Capture;

/// <summary>
/// Fallback 1: DXGI Desktop Duplication capture engine.
/// </summary>
public sealed class DxgiCaptureEngine : ICaptureEngine
{
    public string EngineName => "DXGI Desktop Duplication";
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }

    public event EventHandler<CapturedFrameEventArgs>? FrameArrived;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;

    private int _outputX;
    private int _outputY;
    private int _outputWidth;
    private int _outputHeight;

    private int _cropX;
    private int _cropY;
    private int _cropW;
    private int _cropH;
    private int _stagingW;
    private int _stagingH;
    private int _targetFps = 30;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _isPaused;
    private readonly object _regionLock = new();
    private byte[]? _lastFrame;

    public void Initialize(CaptureMode mode, MonitorInfo? monitor, CaptureRegion? region, WindowInfo? window, int targetFps)
    {
        if (mode == CaptureMode.Window)
        {
            throw new NotSupportedException("DXGI Desktop Duplication does not support isolated occluded window capture.");
        }

        _targetFps = Math.Clamp(targetFps, 1, 240);

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? targetAdapter = null;
        IDXGIOutput1? targetOutput = null;

        // Find the adapter/output matching the requested monitor or region
        int targetX = monitor?.X ?? region?.X ?? 0;
        int targetY = monitor?.Y ?? region?.Y ?? 0;

        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                var desc = output.Description;
                var bounds = desc.DesktopCoordinates;
                bool containsPoint = targetX >= bounds.Left && targetX < bounds.Right &&
                                     targetY >= bounds.Top && targetY < bounds.Bottom;

                if (containsPoint || (monitor == null && region == null && o == 0 && a == 0))
                {
                    targetAdapter = adapter;
                    targetOutput = output.QueryInterface<IDXGIOutput1>();
                    _outputX = bounds.Left;
                    _outputY = bounds.Top;
                    _outputWidth = bounds.Right - bounds.Left;
                    _outputHeight = bounds.Bottom - bounds.Top;
                    output.Dispose();
                    break;
                }
                output.Dispose();
            }

            if (targetOutput != null) break;
            adapter.Dispose();
        }

        if (targetAdapter == null || targetOutput == null)
        {
            throw new InvalidOperationException("No suitable DXGI output found.");
        }

        try
        {
            D3D11.D3D11CreateDevice(
                targetAdapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
                out _device,
                out _context).CheckError();

            _duplication = targetOutput.DuplicateOutput(_device);
        }
        finally
        {
            targetOutput.Dispose();
            targetAdapter.Dispose();
        }

        if (mode == CaptureMode.Region && region != null)
        {
            var norm = region.NormalizeEven();
            _cropX = Math.Clamp(norm.X - _outputX, 0, Math.Max(0, _outputWidth - norm.Width));
            _cropY = Math.Clamp(norm.Y - _outputY, 0, Math.Max(0, _outputHeight - norm.Height));
            FrameWidth = Math.Min(norm.Width, _outputWidth) & ~1;
            FrameHeight = Math.Min(norm.Height, _outputHeight) & ~1;
        }
        else
        {
            _cropX = 0;
            _cropY = 0;
            FrameWidth = _outputWidth & ~1;
            FrameHeight = _outputHeight & ~1;
        }

        _cropW = FrameWidth;
        _cropH = FrameHeight;
        _stagingW = FrameWidth;
        _stagingH = FrameHeight;

        _stagingTexture = CreateStagingTexture(FrameWidth, FrameHeight);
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
        return _device!.CreateTexture2D(stagingDesc);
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
            _cropW = Math.Clamp(norm.Width, 16, _outputWidth) & ~1;
            _cropH = Math.Clamp(norm.Height, 16, _outputHeight) & ~1;
            _cropX = Math.Clamp(norm.X - _outputX, 0, Math.Max(0, _outputWidth - _cropW));
            _cropY = Math.Clamp(norm.Y - _outputY, 0, Math.Max(0, _outputHeight - _cropH));
        }
    }

    public byte[]? CaptureSingleFrame(out int width, out int height)
    {
        width = FrameWidth;
        height = FrameHeight;
        return AcquireFrame(timeoutMs: 100) ?? _lastFrame;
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

            var frame = AcquireFrame(timeoutMs: 16);
            if (frame != null)
            {
                _lastFrame = frame;
            }

            if (_lastFrame != null)
            {
                FrameArrived?.Invoke(this, new CapturedFrameEventArgs
                {
                    BgraData = _lastFrame,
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

    private byte[]? AcquireFrame(int timeoutMs)
    {
        if (_duplication == null || _device == null || _context == null || _stagingTexture == null)
            return null;

        IDXGIResource? desktopResource = null;
        try
        {
            var res = _duplication.AcquireNextFrame((uint)timeoutMs, out _, out desktopResource);
            if (res == Vortice.DXGI.ResultCode.WaitTimeout)
                return null;

            res.CheckError();

            using var texture = desktopResource.QueryInterface<ID3D11Texture2D>();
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

            var srcBox = new Box(cx, cy, 0, cx + cw, cy + ch, 1);
            _context.CopySubresourceRegion(_stagingTexture, 0, 0, 0, 0, texture, 0, srcBox);

            var mapped = _context.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int bytes = cw * ch * 4;
                byte[] buffer = new byte[bytes];
                int dstStride = cw * 4;

                if (mapped.RowPitch == dstStride)
                {
                    Marshal.Copy(mapped.DataPointer, buffer, 0, bytes);
                }
                else
                {
                    for (int row = 0; row < ch; row++)
                    {
                        Marshal.Copy(mapped.DataPointer + row * (int)mapped.RowPitch, buffer, row * dstStride, dstStride);
                    }
                }

                if (cw != FrameWidth || ch != FrameHeight)
                {
                    buffer = BgraFrameScaler.FitToFrame(buffer, cw, ch, dstStride, FrameWidth, FrameHeight);
                }
                return buffer;
            }
            finally
            {
                _context.Unmap(_stagingTexture, 0);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            desktopResource?.Dispose();
            try { _duplication.ReleaseFrame(); } catch { }
        }
    }

    public void Dispose()
    {
        Stop();
        _stagingTexture?.Dispose();
        _duplication?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
