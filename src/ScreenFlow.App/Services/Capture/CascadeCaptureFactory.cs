using ScreenFlow.App.Models;

namespace ScreenFlow.App.Services.Capture;

/// <summary>
/// Cascade capture engine factory: WGC -> DXGI Desktop Duplication -> GDI BitBlt.
/// </summary>
public static class CascadeCaptureFactory
{
    public static ICaptureEngine CreateAndInitialize(
        CaptureMode mode,
        MonitorInfo? monitor,
        CaptureRegion? region,
        WindowInfo? window,
        int targetFps,
        out List<string> fallbackLog)
    {
        fallbackLog = new List<string>();

        // 1. Primary: Windows.Graphics.Capture (WGC)
        try
        {
            var wgc = new WgcCaptureEngine();
            wgc.Initialize(mode, monitor, region, window, targetFps);
            return wgc;
        }
        catch (Exception ex)
        {
            fallbackLog.Add($"WGC unavailable: {ex.Message}");
        }

        // 2. Fallback 1: DXGI Desktop Duplication (not for isolated Window mode)
        if (mode != CaptureMode.Window)
        {
            try
            {
                var dxgi = new DxgiCaptureEngine();
                dxgi.Initialize(mode, monitor, region, window, targetFps);
                return dxgi;
            }
            catch (Exception ex)
            {
                fallbackLog.Add($"DXGI unavailable: {ex.Message}");
            }
        }

        // 3. Fallback 2: GDI BitBlt (works everywhere including RDP & legacy GPUs)
        var gdi = new GdiCaptureEngine();
        gdi.Initialize(mode, monitor, region, window, targetFps);
        return gdi;
    }
}
