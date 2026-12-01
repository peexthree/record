using ScreenFlow.App.Models;

namespace ScreenFlow.App.Services.Capture;

public sealed class CapturedFrameEventArgs : EventArgs
{
    public required byte[] BgraData { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Stride { get; init; }
}

public interface ICaptureEngine : IDisposable
{
    string EngineName { get; }
    int FrameWidth { get; }
    int FrameHeight { get; }

    event EventHandler<CapturedFrameEventArgs>? FrameArrived;

    void Initialize(CaptureMode mode, MonitorInfo? monitor, CaptureRegion? region, WindowInfo? window, int targetFps);
    void Start();
    void Pause();
    void Resume();
    void Stop();

    /// <summary>
    /// Allows moving the capture region while paused.
    /// </summary>
    void UpdateRegion(CaptureRegion newRegion);

    /// <summary>
    /// Captures a single BGRA32 frame synchronously (used for screenshots).
    /// </summary>
    byte[]? CaptureSingleFrame(out int width, out int height);
}
