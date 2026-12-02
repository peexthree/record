using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services.Audio;
using ScreenFlow.App.Services.Capture;

namespace ScreenFlow.App.Services.Encoding;

public sealed class FfmpegRecordingSession : IDisposable
{
    private readonly string _ffmpegPath;
    private readonly ICaptureEngine _captureEngine;
    private readonly BlockingCollection<byte[]> _frameQueue = new(boundedCapacity: 12);

    private Process? _ffmpegProcess;
    private Stream? _videoStdin;
    private Task? _writerTask;
    private readonly System.Text.StringBuilder _ffmpegErrors = new();

    private string _tempMkvPath = "";
    private string _finalOutputPath = "";
    private ContainerFormat _targetContainer;
    private string _encoderUsed = "libx264";

    private volatile bool _isStopped;
    private int _droppedFrames;
    private readonly Stopwatch _activeDurationSw = new();

    public string EncoderUsed => _encoderUsed;
    public TimeSpan ActiveDuration => _activeDurationSw.Elapsed;
    public string LastFfmpegError => _ffmpegErrors.ToString();

    public FfmpegRecordingSession(string ffmpegPath, ICaptureEngine captureEngine)
    {
        _ffmpegPath = ffmpegPath;
        _captureEngine = captureEngine;
    }

    public async Task StartAsync(
        AppSettings settings,
        AudioMixerService.AudioPipeConfig audioPipes,
        string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);

        string baseName = string.Format(settings.FileNamePattern, DateTime.Now);
        foreach (char c in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(c, '_');

        string ext = settings.ContainerFormat switch
        {
            ContainerFormat.Mp4 => ".mp4",
            ContainerFormat.Mkv => ".mkv",
            ContainerFormat.WebM => ".webm",
            ContainerFormat.Gif => ".gif",
            _ => ".mp4"
        };

        _targetContainer = settings.ContainerFormat;
        _finalOutputPath = Path.Combine(outputDirectory, baseName + ext);
        // Always record to crash-safe MKV first
        _tempMkvPath = Path.Combine(outputDirectory, $".{baseName}_temp_{Guid.NewGuid():N}.mkv");

        int fps = settings.IsAdvancedMode
            ? settings.ManualFps
            : settings.QualityPreset switch
            {
                QualityPreset.Report => 24,
                QualityPreset.Standard => 60,
                QualityPreset.MaxQuality => 60,
                _ => 30
            };

        _encoderUsed = await EncoderDetector.ResolveEncoderAsync(
            _ffmpegPath,
            settings.IsAdvancedMode ? settings.EncoderOption : VideoEncoderOption.Auto);

        string scaleFilter = BuildScaleFilter(settings, _captureEngine.FrameWidth, _captureEngine.FrameHeight);

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };

        AddArgs(psi,
            "-y", "-hide_banner", "-loglevel", "warning",
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-s", $"{_captureEngine.FrameWidth}x{_captureEngine.FrameHeight}",
            "-r", fps.ToString(), "-i", "-");

        bool hasSeparate = !string.IsNullOrEmpty(audioPipes.SystemPipe) && !string.IsNullOrEmpty(audioPipes.MicPipe);
        bool hasMixed = !string.IsNullOrEmpty(audioPipes.MixedPipe);

        if (hasSeparate)
        {
            AddArgs(psi, "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", audioPipes.SystemPipe!);
            AddArgs(psi, "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", audioPipes.MicPipe!);
        }
        else if (hasMixed)
        {
            AddArgs(psi, "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", audioPipes.MixedPipe!);
        }

        if (!string.IsNullOrEmpty(scaleFilter))
        {
            AddArgs(psi, "-vf", scaleFilter);
        }

        AddArgs(psi, BuildVideoCodecArgsList(settings, _encoderUsed, fps));

        int audioBitrate = settings.IsAdvancedMode
            ? Math.Clamp(settings.AudioBitrateKbps, 96, 320)
            : 192;

        string denoiseFilter = settings.NoiseSuppressionLevel switch
        {
            NoiseSuppressionLevel.Light => "afftdn=nf=-20",
            NoiseSuppressionLevel.Strong => "afftdn=nf=-35",
            _ => "afftdn=nf=-25"
        };

        if (hasSeparate)
        {
            AddArgs(psi, "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:a", "aac", "-b:a", $"{audioBitrate}k");
            if (settings.EnableNoiseSuppression)
            {
                AddArgs(psi, "-filter:a:1", denoiseFilter);
            }
            AddArgs(psi, "-metadata:s:a:0", "title=System", "-metadata:s:a:1", "title=Microphone");
        }
        else if (hasMixed)
        {
            if (settings.EnableNoiseSuppression && settings.CaptureMicrophone)
            {
                AddArgs(psi, "-af", denoiseFilter);
            }
            AddArgs(psi, "-c:a", "aac", "-b:a", $"{audioBitrate}k");
        }

        psi.ArgumentList.Add(_tempMkvPath);

        _ffmpegProcess = new Process { StartInfo = psi };

        _ffmpegProcess.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                lock (_ffmpegErrors)
                {
                    if (_ffmpegErrors.Length < 16384)
                        _ffmpegErrors.AppendLine(e.Data);
                }
            }
        };

        _ffmpegProcess.Start();
        _ffmpegProcess.BeginErrorReadLine();
        _videoStdin = _ffmpegProcess.StandardInput.BaseStream;

        _captureEngine.FrameArrived += OnFrameArrived;
        _writerTask = Task.Run(WriteFramesLoop);

        _activeDurationSw.Start();
        _captureEngine.Start();
    }

    public void Pause()
    {
        _captureEngine.Pause();
        _activeDurationSw.Stop();
    }

    public void Resume()
    {
        _activeDurationSw.Start();
        _captureEngine.Resume();
    }

    public async Task<RecordingResult> StopAndFinalizeAsync()
    {
        _isStopped = true;
        _activeDurationSw.Stop();
        _captureEngine.FrameArrived -= OnFrameArrived;
        _captureEngine.Stop();

        _frameQueue.CompleteAdding();
        if (_writerTask != null)
        {
            await _writerTask;
        }

        try
        {
            _videoStdin?.Flush();
            _videoStdin?.Close();
        }
        catch { }

        if (_ffmpegProcess != null)
        {
            using var cts = new CancellationTokenSource(10000);
            try
            {
                await _ffmpegProcess.WaitForExitAsync(cts.Token);
            }
            catch
            {
                try { _ffmpegProcess.Kill(entireProcessTree: true); } catch { }
            }
        }

        // Crash-safe remux / export from MKV to final container
        if (File.Exists(_tempMkvPath))
        {
            if (_targetContainer == ContainerFormat.Mkv)
            {
                File.Move(_tempMkvPath, _finalOutputPath, overwrite: true);
            }
            else if (_targetContainer == ContainerFormat.Mp4)
            {
                bool remuxOk = await RunFfmpegArgsAsync("-y", "-hide_banner", "-loglevel", "error", "-i", _tempMkvPath, "-map", "0", "-c", "copy", "-movflags", "+faststart", _finalOutputPath);
                if (remuxOk && File.Exists(_finalOutputPath))
                {
                    File.Delete(_tempMkvPath);
                }
                else
                {
                    // Fallback: keep MKV if remux failed
                    _finalOutputPath = Path.ChangeExtension(_finalOutputPath, ".mkv");
                    File.Move(_tempMkvPath, _finalOutputPath, overwrite: true);
                }
            }
            else if (_targetContainer == ContainerFormat.WebM)
            {
                bool ok = await RunFfmpegArgsAsync("-y", "-hide_banner", "-loglevel", "error", "-i", _tempMkvPath, "-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0", "-c:a", "libopus", _finalOutputPath);
                if (ok && File.Exists(_finalOutputPath)) File.Delete(_tempMkvPath);
            }
            else if (_targetContainer == ContainerFormat.Gif)
            {
                bool ok = await RunFfmpegArgsAsync("-y", "-hide_banner", "-loglevel", "error", "-t", "30", "-i", _tempMkvPath, "-vf", "fps=15,scale=iw:-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse", _finalOutputPath);
                if (ok && File.Exists(_finalOutputPath)) File.Delete(_tempMkvPath);
            }
        }

        long size = File.Exists(_finalOutputPath) ? new FileInfo(_finalOutputPath).Length : 0;
        if (size == 0)
        {
            WriteDiagnosticLog($"Final output missing or empty: {_finalOutputPath}\n{_ffmpegErrors}");
        }

        return new RecordingResult(
            OutputPath: _finalOutputPath,
            RawMkvPath: _tempMkvPath,
            Duration: _activeDurationSw.Elapsed,
            FileSizeBytes: size,
            CaptureEngineUsed: _captureEngine.EngineName,
            EncoderUsed: _encoderUsed);
    }

    private static void WriteDiagnosticLog(string message)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenFlow", "logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, $"ffmpeg_{DateTime.Now:yyyy-MM-dd}.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] {message}\n---\n");
        }
        catch { }
    }

    private void OnFrameArrived(object? sender, CapturedFrameEventArgs e)
    {
        if (_isStopped || _frameQueue.IsAddingCompleted)
            return;

        if (!_frameQueue.TryAdd(e.BgraData))
        {
            Interlocked.Increment(ref _droppedFrames);
        }
    }

    private void WriteFramesLoop()
    {
        try
        {
            foreach (var frame in _frameQueue.GetConsumingEnumerable())
            {
                if (_videoStdin == null) break;

                // Compensate dropped frames to keep audio/video timeline in sync
                int dropped = Interlocked.Exchange(ref _droppedFrames, 0);
                int repeats = Math.Min(dropped, 5);
                for (int i = 0; i < repeats; i++)
                {
                    _videoStdin.Write(frame, 0, frame.Length);
                }

                _videoStdin.Write(frame, 0, frame.Length);
            }
        }
        catch
        {
            // Pipe closed
        }
    }

    private static void AddArgs(ProcessStartInfo psi, params string[] args)
    {
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
    }

    private Task<bool> RunFfmpegArgsAsync(params string[] args)
        => RunStaticFfmpegArgsAsync(_ffmpegPath, args);

    private static string BuildScaleFilter(AppSettings settings, int srcWidth, int srcHeight)
    {
        int maxHeight;
        if (settings.IsAdvancedMode)
        {
            maxHeight = settings.ManualResolution switch
            {
                ResolutionOption.Uhd4K => 2160,
                ResolutionOption.Qhd1440 => 1440,
                ResolutionOption.Fhd1080 => 1080,
                ResolutionOption.Hd720 => 720,
                ResolutionOption.Sd480 => 480,
                _ => int.MaxValue // Native
            };
        }
        else
        {
            maxHeight = settings.QualityPreset switch
            {
                QualityPreset.Report => 720,
                QualityPreset.Standard => 1080,
                QualityPreset.MaxQuality => 2160,
                _ => 1080
            };
        }

        if (srcHeight <= maxHeight)
            return "";

        // Keep aspect ratio and ensure even dimensions
        return $"scale=-2:{maxHeight}";
    }

    private static string[] BuildVideoCodecArgsList(AppSettings settings, string encoder, int fps)
    {
        if (!settings.IsAdvancedMode)
        {
            return settings.QualityPreset switch
            {
                QualityPreset.Report => encoder switch
                {
                    "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-cq", "30", "-pix_fmt", "yuv420p" },
                    "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "balanced", "-qp_i", "30", "-qp_p", "30", "-pix_fmt", "yuv420p" },
                    "h264_qsv" => new[] { "-c:v", "h264_qsv", "-global_quality", "30", "-pix_fmt", "yuv420p" },
                    _ => new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "28", "-pix_fmt", "yuv420p" }
                },
                QualityPreset.MaxQuality => encoder switch
                {
                    "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p6", "-cq", "16", "-pix_fmt", "yuv420p" },
                    "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "quality", "-qp_i", "16", "-qp_p", "16", "-pix_fmt", "yuv420p" },
                    "h264_qsv" => new[] { "-c:v", "h264_qsv", "-global_quality", "16", "-pix_fmt", "yuv420p" },
                    _ => new[] { "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p" }
                },
                _ => encoder switch
                {
                    "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "22", "-pix_fmt", "yuv420p" },
                    "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "balanced", "-qp_i", "22", "-qp_p", "22", "-pix_fmt", "yuv420p" },
                    "h264_qsv" => new[] { "-c:v", "h264_qsv", "-global_quality", "22", "-pix_fmt", "yuv420p" },
                    _ => new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "22", "-pix_fmt", "yuv420p" }
                }
            };
        }

        string pixFmt = (settings.ChromaFormat == ChromaFormatOption.Yuv444 && encoder is "libx264" or "h264_nvenc")
            ? "yuv444p"
            : "yuv420p";

        string profile = pixFmt == "yuv444p"
            ? (encoder == "libx264" ? "high444" : "high444p")
            : settings.H264Profile switch
            {
                H264ProfileOption.Main => "main",
                H264ProfileOption.Baseline => "baseline",
                _ => "high"
            };

        var extra = new List<string> { "-pix_fmt", pixFmt, "-profile:v", profile };
        if (settings.KeyframeIntervalSec > 0)
        {
            extra.Add("-g");
            extra.Add((fps * Math.Clamp(settings.KeyframeIntervalSec, 1, 10)).ToString());
        }

        string nvPreset = settings.EncoderSpeed switch
        {
            EncoderSpeedPreset.Fast => "p3",
            EncoderSpeedPreset.Quality => "p7",
            _ => "p5"
        };
        string x264Preset = settings.EncoderSpeed switch
        {
            EncoderSpeedPreset.Fast => "ultrafast",
            EncoderSpeedPreset.Quality => "medium",
            _ => "veryfast"
        };
        string amfQuality = settings.EncoderSpeed switch
        {
            EncoderSpeedPreset.Fast => "speed",
            EncoderSpeedPreset.Quality => "quality",
            _ => "balanced"
        };

        var result = new List<string>();
        if (settings.RateControlMode == RateControlMode.Cbr)
        {
            int kbps = Math.Clamp(settings.BitrateKbps, 500, 100000);
            result.AddRange(new[] { "-c:v", encoder, "-b:v", $"{kbps}k", "-maxrate", $"{kbps}k", "-bufsize", $"{kbps * 2}k" });
        }
        else if (settings.RateControlMode == RateControlMode.Vbr)
        {
            int kbps = Math.Clamp(settings.BitrateKbps, 500, 100000);
            int maxKbps = (int)(kbps * 1.5);
            result.AddRange(new[] { "-c:v", encoder, "-b:v", $"{kbps}k", "-maxrate", $"{maxKbps}k", "-bufsize", $"{maxKbps * 2}k" });
        }
        else
        {
            int crf = Math.Clamp(settings.CrfValue, 10, 40);
            result.AddRange(encoder switch
            {
                "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", nvPreset, "-cq", crf.ToString() },
                "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", amfQuality, "-qp_i", crf.ToString(), "-qp_p", crf.ToString() },
                "h264_qsv" => new[] { "-c:v", "h264_qsv", "-global_quality", crf.ToString() },
                _ => new[] { "-c:v", "libx264", "-preset", x264Preset, "-crf", crf.ToString() }
            });
        }

        result.AddRange(extra);
        return result.ToArray();
    }

    public static async Task<bool> TrimWithoutReencodeAsync(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        TimeSpan start,
        TimeSpan end,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string ss = start.ToString(@"hh\:mm\:ss\.fff");
        string to = end.ToString(@"hh\:mm\:ss\.fff");
        var total = end - start;
        return await RunStaticFfmpegWithProgressArgsAsync(
            ffmpegPath,
            new[] { "-y", "-hide_banner", "-loglevel", "error", "-ss", ss, "-to", to, "-i", inputPath, "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", outputPath },
            total,
            progress,
            ct);
    }

    public static async Task<bool> ExportVertical9x16Async(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        TimeSpan totalDuration,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string vf = "split[bg][fg];[bg]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=25:5[bgb];[fg]scale=1080:-2:force_original_aspect_ratio=decrease[fgs];[bgb][fgs]overlay=(W-w)/2:(H-h)/2";
        return await RunStaticFfmpegWithProgressArgsAsync(
            ffmpegPath,
            new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-vf", vf, "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "copy", outputPath },
            totalDuration,
            progress,
            ct);
    }

    public static async Task<bool> ExportGifAsync(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        TimeSpan totalDuration,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var effective = totalDuration.TotalSeconds > 30 ? TimeSpan.FromSeconds(30) : totalDuration;
        return await RunStaticFfmpegWithProgressArgsAsync(
            ffmpegPath,
            new[] { "-y", "-hide_banner", "-loglevel", "error", "-t", "30", "-i", inputPath, "-vf", "fps=15,scale=iw:-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse", outputPath },
            effective,
            progress,
            ct);
    }

    public static async Task<bool> CompressToTargetSizeAsync(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        TimeSpan totalDuration,
        int targetSizeMb,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        double seconds = Math.Max(1.0, totalDuration.TotalSeconds);
        double totalKbps = (targetSizeMb * 8192.0 * 0.90) / seconds;
        int audioKbps = totalKbps > 300 ? 96 : 64;
        int videoKbps = Math.Clamp((int)(totalKbps - audioKbps), 150, 20000);

        return await RunStaticFfmpegWithProgressArgsAsync(
            ffmpegPath,
            new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-c:v", "libx264", "-preset", "veryfast", "-b:v", $"{videoKbps}k", "-maxrate", $"{videoKbps}k", "-bufsize", $"{videoKbps * 2}k", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", $"{audioKbps}k", "-movflags", "+faststart", outputPath },
            totalDuration,
            progress,
            ct);
    }

    public static async Task<bool> ExtractThumbnailAsync(string ffmpegPath, string videoPath, string imagePath)
    {
        return await RunStaticFfmpegArgsAsync(
            ffmpegPath,
            "-y", "-hide_banner", "-loglevel", "error", "-ss", "00:00:00.2", "-i", videoPath, "-vframes", "1", "-q:v", "2", imagePath);
    }

    public static async Task<bool> RecoverMkvToMp4Async(string ffmpegPath, string mkvPath, string mp4Path)
    {
        return await RunStaticFfmpegArgsAsync(
            ffmpegPath,
            "-y", "-hide_banner", "-loglevel", "error", "-i", mkvPath, "-map", "0", "-c", "copy", "-movflags", "+faststart", mp4Path);
    }

    public static async Task<bool> ExtractAudioMp3Async(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        TimeSpan totalDuration,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        return await RunStaticFfmpegWithProgressArgsAsync(
            ffmpegPath,
            new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-vn", "-c:a", "libmp3lame", "-q:a", "2", outputPath },
            totalDuration,
            progress,
            ct);
    }

    public static async Task<bool> CutMiddleAsync(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        TimeSpan cutStart,
        TimeSpan cutEnd,
        TimeSpan totalDuration,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"sf_cut_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string ext = Path.GetExtension(inputPath);
            string seg1 = Path.Combine(tempDir, $"seg1{ext}");
            string seg2 = Path.Combine(tempDir, $"seg2{ext}");
            string listFile = Path.Combine(tempDir, "list.txt");

            progress?.Report(0.15);
            bool ok1 = await RunStaticFfmpegArgsAsync(ffmpegPath, "-y", "-hide_banner", "-loglevel", "error",
                "-ss", "00:00:00.000", "-to", cutStart.ToString(@"hh\:mm\:ss\.fff"), "-i", inputPath, "-c", "copy", "-avoid_negative_ts", "make_zero", seg1);
            if (!ok1 || ct.IsCancellationRequested) return false;

            progress?.Report(0.5);
            bool ok2 = await RunStaticFfmpegArgsAsync(ffmpegPath, "-y", "-hide_banner", "-loglevel", "error",
                "-ss", cutEnd.ToString(@"hh\:mm\:ss\.fff"), "-i", inputPath, "-c", "copy", "-avoid_negative_ts", "make_zero", seg2);
            if (!ok2 || ct.IsCancellationRequested) return false;

            await File.WriteAllTextAsync(listFile, $"file '{seg1.Replace("'", "'\\''")}'\nfile '{seg2.Replace("'", "'\\''")}'\n", ct);

            progress?.Report(0.75);
            bool okMerge = await RunStaticFfmpegArgsAsync(ffmpegPath, "-y", "-hide_banner", "-loglevel", "error",
                "-f", "concat", "-safe", "0", "-i", listFile, "-c", "copy", "-movflags", "+faststart", outputPath);
            progress?.Report(1.0);
            return okMerge;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static async Task<bool> ApplyAutoZoomAsync(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        int videoWidth,
        int videoHeight,
        TimeSpan totalDuration,
        IReadOnlyList<ClickZoomEvent> clicks,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (clicks.Count == 0)
            return false;

        // Merge clicks within 2.2s so zoom stays smooth and cinematic
        var merged = new List<ClickZoomEvent>();
        foreach (var c in clicks.OrderBy(x => x.TimeSeconds))
        {
            if (merged.Count == 0 || c.TimeSeconds - merged[^1].TimeSeconds >= 2.2)
                merged.Add(c);
        }

        // Build smooth per-click zoom pulse (0.35s ease-in, 1.1s hold at 1.55x, 0.45s ease-out)
        var zoomTerms = new List<string>();
        var cxTerms = new List<string>();
        var cyTerms = new List<string>();

        foreach (var c in merged.Take(25))
        {
            string t0 = c.TimeSeconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            string t1 = (c.TimeSeconds + 0.35).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            string t2 = (c.TimeSeconds + 1.45).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            string t3 = (c.TimeSeconds + 1.90).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

            // Triangle/trapezoid envelope 0..1
            string env = $"if(between(t,{t0},{t1}),(t-{t0})/0.35,if(between(t,{t1},{t2}),1,if(between(t,{t2},{t3}),({t3}-t)/0.45,0)))";
            zoomTerms.Add(env);

            string nx = Math.Clamp(c.NormX, 0.15, 0.85).ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            string ny = Math.Clamp(c.NormY, 0.15, 0.85).ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            cxTerms.Add($"if(between(t,{t0},{t3}),{nx},0)");
            cyTerms.Add($"if(between(t,{t0},{t3}),{ny},0)");
        }

        string zEnv = $"min(1,{string.Join("+", zoomTerms)})";
        string zExpr = $"1+0.55*({zEnv})";
        string cxExpr = $"max(0.15,min(0.85,if(gt({zEnv},0.01),{string.Join("+", cxTerms)},0.5)))";
        string cyExpr = $"max(0.15,min(0.85,if(gt({zEnv},0.01),{string.Join("+", cyTerms)},0.5)))";

        int outW = Math.Max(16, videoWidth & ~1);
        int outH = Math.Max(16, videoHeight & ~1);

        string vf = $"crop=w='trunc(iw/({zExpr})/2)*2':h='trunc(ih/({zExpr})/2)*2':x='max(0,min(iw-ow,iw*({cxExpr})-ow/2))':y='max(0,min(ih-oh,ih*({cyExpr})-oh/2))',scale={outW}:{outH}:flags=lanczos";

        return await RunStaticFfmpegWithProgressArgsAsync(
            ffmpegPath,
            new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-vf", vf, "-c:v", "libx264", "-preset", "veryfast", "-crf", "19", "-pix_fmt", "yuv420p", "-c:a", "copy", "-movflags", "+faststart", outputPath },
            totalDuration,
            progress,
            ct);
    }

    private static async Task<bool> RunStaticFfmpegWithProgressArgsAsync(
        string ffmpegPath,
        string[] arguments,
        TimeSpan totalDuration,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-progress");
            psi.ArgumentList.Add("pipe:1");
            psi.ArgumentList.Add("-nostats");
            foreach (var a in arguments) psi.ArgumentList.Add(a);

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            _ = proc.StandardError.ReadToEndAsync(ct);

            double totalUs = Math.Max(1.0, totalDuration.TotalMicroseconds);
            while (!proc.StandardOutput.EndOfStream)
            {
                if (ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return false;
                }

                var line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line == null) break;
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan("out_time_us=".Length), out long us))
                {
                    progress?.Report(Math.Clamp(us / totalUs, 0.0, 0.99));
                }
            }

            await proc.WaitForExitAsync(ct);
            progress?.Report(1.0);
            return proc.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog($"Static ffmpeg error: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> RunStaticFfmpegArgsAsync(string ffmpegPath, params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in arguments) psi.ArgumentList.Add(a);

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void SavePngScreenshot(byte[] bgra, int width, int height, string outputPath)
    {
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        bmp.Save(outputPath, ImageFormat.Png);
    }

    public void Dispose()
    {
        _frameQueue.Dispose();
        _ffmpegProcess?.Dispose();
    }
}
