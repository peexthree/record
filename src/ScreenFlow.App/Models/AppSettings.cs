using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenFlow.App.Models;

public sealed class AppSettings
{
    public CaptureMode CaptureMode { get; set; } = CaptureMode.Region;
    public CaptureRegion LastRegion { get; set; } = new(100, 100, 1280, 720);
    public string? SelectedMonitorDevice { get; set; }

    public bool IsAdvancedMode { get; set; } = false;
    public QualityPreset QualityPreset { get; set; } = QualityPreset.Standard;

    // Advanced video settings
    public int ManualFps { get; set; } = 60;
    public ResolutionOption ManualResolution { get; set; } = ResolutionOption.Native;
    public VideoEncoderOption EncoderOption { get; set; } = VideoEncoderOption.Auto;
    public EncoderSpeedPreset EncoderSpeed { get; set; } = EncoderSpeedPreset.Balanced;
    public ContainerFormat ContainerFormat { get; set; } = ContainerFormat.Mp4;
    public RateControlMode RateControlMode { get; set; } = RateControlMode.Crf;
    public ChromaFormatOption ChromaFormat { get; set; } = ChromaFormatOption.Yuv420;
    public H264ProfileOption H264Profile { get; set; } = H264ProfileOption.High;
    public int KeyframeIntervalSec { get; set; } = 2; // 0 = Auto
    public int CrfValue { get; set; } = 22;
    public int BitrateKbps { get; set; } = 8000;
    public int AudioBitrateKbps { get; set; } = 192;
    public bool CaptureCursor { get; set; } = true;
    public bool HighProcessPriority { get; set; } = false;
    public NoiseSuppressionLevel NoiseSuppressionLevel { get; set; } = NoiseSuppressionLevel.Standard;

    // Audio settings
    public bool CaptureSystemAudio { get; set; } = true;
    public double SystemAudioVolume { get; set; } = 1.0;
    public bool CaptureMicrophone { get; set; } = true;
    public string? SelectedMicrophoneId { get; set; }
    public double MicrophoneVolume { get; set; } = 1.0;
    public bool EnableNoiseSuppression { get; set; } = false;
    public bool SeparateAudioTracks { get; set; } = false;

    // Presentation & Viral Overlays (all off by default per spec)
    public bool EnableWebcamOverlay { get; set; } = false;
    public string? SelectedWebcamId { get; set; }
    public bool WebcamCircleShape { get; set; } = true;
    public bool WebcamMirror { get; set; } = true;
    public bool EnableClickHighlight { get; set; } = false;
    public bool EnableKeystrokeHud { get; set; } = false;
    public bool AutoFadeAnnotations { get; set; } = false;

    // Output & behavior
    public string OutputDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "ScreenFlow");
    public string FileNamePattern { get; set; } = "Запись_{0:yyyy-MM-dd_HH-mm-ss}";
    public bool CountdownEnabled { get; set; } = true;
    public bool ShowPreviewAfterStop { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool CopyScreenshotToClipboard { get; set; } = true;
    public int AutoStopMinutes { get; set; } = 0; // 0 = disabled
    public string LastSeenVersion { get; set; } = "";

    // Global Hotkeys (VirtualKey + Modifiers)
    public string HotkeyStartStop { get; set; } = "Ctrl+Shift+R";
    public string HotkeyPauseResume { get; set; } = "Ctrl+Shift+P";
    public string HotkeyScreenshot { get; set; } = "Ctrl+Shift+S";
    public string HotkeyDraw { get; set; } = "Ctrl+Shift+D";
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsPath;

    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        bool isInstalled = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
        string portablePath = Path.Combine(AppContext.BaseDirectory, "settings.json");

        if (!isInstalled && CanWriteToDirectory(AppContext.BaseDirectory))
        {
            _settingsPath = portablePath;
        }
        else
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenFlow");
            Directory.CreateDirectory(appDataDir);
            _settingsPath = Path.Combine(appDataDir, "settings.json");
        }

        Current = Load();
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".write_test_{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                    return loaded;
            }
        }
        catch
        {
            // Fallback to defaults if corrupted
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore write errors in read-only directories
        }
    }
}
