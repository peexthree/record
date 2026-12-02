namespace ScreenFlow.App.Models;

public enum CaptureMode
{
    Region,
    FullScreen,
    Window
}

public enum AspectRatioPreset
{
    Free,
    Ratio16x9,
    Ratio9x16,
    Ratio1x1,
    Ratio4x3
}

public enum QualityPreset
{
    Report,      // Для отчета: 720p/1080p, 24-30 FPS, высокое сжатие
    Standard,    // Стандарт: 1080p, 60 FPS, оптимальный битрейт
    MaxQuality,  // Максимум качества: до 4K, 60 FPS, высокий битрейт
    Custom       // Расширенные настройки
}

public enum VideoEncoderOption
{
    Auto,
    Nvenc,
    Amf,
    QuickSync,
    X264
}

public enum ContainerFormat
{
    Mp4,
    Mkv,
    WebM,
    Gif
}

public enum RateControlMode
{
    Crf,
    Cbr,
    Vbr
}

public enum ResolutionOption
{
    Native,
    Uhd4K,
    Qhd1440,
    Fhd1080,
    Hd720,
    Sd480
}

public enum EncoderSpeedPreset
{
    Fast,
    Balanced,
    Quality
}

public enum ChromaFormatOption
{
    Yuv420,
    Yuv444
}

public enum H264ProfileOption
{
    High,
    Main,
    Baseline
}

public enum NoiseSuppressionLevel
{
    Light,
    Standard,
    Strong
}

public sealed record CaptureRegion(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width >= 16 && Height >= 16;

    /// <summary>
    /// Ensures width and height are even numbers (required by H.264 / yuv420p encoders).
    /// </summary>
    public CaptureRegion NormalizeEven()
    {
        int w = Math.Max(16, Width & ~1);
        int h = Math.Max(16, Height & ~1);
        return new CaptureRegion(X, Y, w, h);
    }
}

public sealed record MonitorInfo(
    string DeviceName,
    string FriendlyName,
    int X,
    int Y,
    int Width,
    int Height,
    double DpiScale,
    bool IsPrimary,
    nint HMonitor)
{
    public string DisplayLabel => IsPrimary
        ? $"{FriendlyName} ({Width}x{Height}, {(int)(DpiScale * 100)}% — Основной)"
        : $"{FriendlyName} ({Width}x{Height}, {(int)(DpiScale * 100)}%)";

    public override string ToString() => DisplayLabel;
}

public sealed record WindowInfo(
    nint Hwnd,
    string Title,
    string ProcessName,
    int Width,
    int Height)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(ProcessName)
        ? Title
        : $"[{ProcessName}] {Title}";

    public override string ToString() => DisplayLabel;
}

public sealed record AudioDeviceInfo(
    string Id,
    string Name,
    bool IsDefault)
{
    public string DisplayLabel => IsDefault ? $"{Name} (По умолчанию)" : Name;

    public override string ToString() => DisplayLabel;
}

public sealed record WebcamDeviceInfo(
    string Id,
    string Name)
{
    public override string ToString() => Name;
}

public sealed record ClickZoomEvent(double TimeSeconds, double NormX, double NormY);

public sealed record RecordingResult(
    string OutputPath,
    string RawMkvPath,
    TimeSpan Duration,
    long FileSizeBytes,
    string CaptureEngineUsed,
    string EncoderUsed,
    List<ClickZoomEvent>? ClickEvents = null);
