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

        string videoCodecArgs = BuildVideoCodecArgs(settings, _encoderUsed);
        string scaleFilter = BuildScaleFilter(settings, _captureEngine.FrameWidth, _captureEngine.FrameHeight);

        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel warning",
            $"-f rawvideo -pix_fmt bgra -s {_captureEngine.FrameWidth}x{_captureEngine.FrameHeight} -r {fps} -i -"
        };

        bool hasSeparate = !string.IsNullOrEmpty(audioPipes.SystemPipe) && !string.IsNullOrEmpty(audioPipes.MicPipe);
        bool hasMixed = !string.IsNullOrEmpty(audioPipes.MixedPipe);

        if (hasSeparate)
        {
            args.Add($"-f s16le -ar 48000 -ac 2 -i \"{audioPipes.SystemPipe}\"");
            args.Add($"-f s16le -ar 48000 -ac 2 -i \"{audioPipes.MicPipe}\"");
        }
        else if (hasMixed)
        {
            args.Add($"-f s16le -ar 48000 -ac 2 -i \"{audioPipes.MixedPipe}\"");
        }

        if (!string.IsNullOrEmpty(scaleFilter))
        {
            args.Add($"-vf \"{scaleFilter}\"");
        }

        args.Add(videoCodecArgs);

        if (hasSeparate)
        {
            args.Add("-map 0:v -map 1:a -map 2:a -c:a aac -b:a 192k");
            if (settings.EnableNoiseSuppression)
            {
                args.Add("-filter:a:1 \"afftdn=nf=-25\"");
            }
            args.Add("-metadata:s:a:0 title=\"System\" -metadata:s:a:1 title=\"Microphone\"");
        }
        else if (hasMixed)
        {
            if (settings.EnableNoiseSuppression && settings.CaptureMicrophone)
            {
                args.Add("-af \"afftdn=nf=-25\"");
            }
            args.Add("-c:a aac -b:a 192k");
        }

        args.Add($"\"{_tempMkvPath}\"");

        _ffmpegProcess = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = string.Join(" ", args),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true
            }
        };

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
                bool remuxOk = await RunFfmpegAsync($"-y -hide_banner -loglevel error -i \"{_tempMkvPath}\" -map 0 -c copy -movflags +faststart \"{_finalOutputPath}\"");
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
                bool ok = await RunFfmpegAsync($"-y -hide_banner -loglevel error -i \"{_tempMkvPath}\" -c:v libvpx-vp9 -crf 32 -b:v 0 -c:a libopus \"{_finalOutputPath}\"");
                if (ok && File.Exists(_finalOutputPath)) File.Delete(_tempMkvPath);
            }
            else if (_targetContainer == ContainerFormat.Gif)
            {
                bool ok = await RunFfmpegAsync($"-y -hide_banner -loglevel error -t 30 -i \"{_tempMkvPath}\" -vf \"fps=15,scale=iw:-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse\" \"{_finalOutputPath}\"");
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

        // Drop frame if encoder lags behind to prevent OOM
        _frameQueue.TryAdd(e.BgraData);
    }

    private void WriteFramesLoop()
    {
        try
        {
            foreach (var frame in _frameQueue.GetConsumingEnumerable())
            {
                if (_videoStdin == null) break;
                _videoStdin.Write(frame, 0, frame.Length);
            }
        }
        catch
        {
            // Pipe closed
        }
    }

    private async Task<bool> RunFfmpegAsync(string arguments)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildScaleFilter(AppSettings settings, int srcWidth, int srcHeight)
    {
        if (settings.IsAdvancedMode)
            return "";

        int maxHeight = settings.QualityPreset switch
        {
            QualityPreset.Report => 720,
            QualityPreset.Standard => 1080,
            QualityPreset.MaxQuality => 2160,
            _ => 1080
        };

        if (srcHeight <= maxHeight)
            return "";

        // Keep aspect ratio and ensure even dimensions
        return $"scale=-2:{maxHeight}";
    }

    private static string BuildVideoCodecArgs(AppSettings settings, string encoder)
    {
        if (!settings.IsAdvancedMode)
        {
            return settings.QualityPreset switch
            {
                QualityPreset.Report => encoder switch
                {
                    "h264_nvenc" => "-c:v h264_nvenc -preset p4 -cq 30 -pix_fmt yuv420p",
                    "h264_amf" => "-c:v h264_amf -quality balanced -qp_i 30 -qp_p 30 -pix_fmt yuv420p",
                    "h264_qsv" => "-c:v h264_qsv -global_quality 30 -pix_fmt yuv420p",
                    _ => "-c:v libx264 -preset veryfast -crf 28 -pix_fmt yuv420p"
                },
                QualityPreset.MaxQuality => encoder switch
                {
                    "h264_nvenc" => "-c:v h264_nvenc -preset p6 -cq 16 -pix_fmt yuv420p",
                    "h264_amf" => "-c:v h264_amf -quality quality -qp_i 16 -qp_p 16 -pix_fmt yuv420p",
                    "h264_qsv" => "-c:v h264_qsv -global_quality 16 -pix_fmt yuv420p",
                    _ => "-c:v libx264 -preset fast -crf 16 -pix_fmt yuv420p"
                },
                _ => encoder switch // Standard
                {
                    "h264_nvenc" => "-c:v h264_nvenc -preset p5 -cq 22 -pix_fmt yuv420p",
                    "h264_amf" => "-c:v h264_amf -quality balanced -qp_i 22 -qp_p 22 -pix_fmt yuv420p",
                    "h264_qsv" => "-c:v h264_qsv -global_quality 22 -pix_fmt yuv420p",
                    _ => "-c:v libx264 -preset veryfast -crf 22 -pix_fmt yuv420p"
                }
            };
        }

        if (settings.RateControlMode == RateControlMode.Cbr)
        {
            int kbps = Math.Clamp(settings.BitrateKbps, 500, 50000);
            return $"-c:v {encoder} -b:v {kbps}k -maxrate {kbps}k -bufsize {kbps * 2}k -pix_fmt yuv420p";
        }

        int crf = Math.Clamp(settings.CrfValue, 12, 40);
        return encoder switch
        {
            "h264_nvenc" => $"-c:v h264_nvenc -preset p5 -cq {crf} -pix_fmt yuv420p",
            "h264_amf" => $"-c:v h264_amf -qp_i {crf} -qp_p {crf} -pix_fmt yuv420p",
            "h264_qsv" => $"-c:v h264_qsv -global_quality {crf} -pix_fmt yuv420p",
            _ => $"-c:v libx264 -preset veryfast -crf {crf} -pix_fmt yuv420p"
        };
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
        return await RunStaticFfmpegWithProgressAsync(
            ffmpegPath,
            $"-y -hide_banner -loglevel error -ss {ss} -to {to} -i \"{inputPath}\" -map 0 -c copy -avoid_negative_ts make_zero \"{outputPath}\"",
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
        // Blurred scaled background + centered sharp foreground in 1080x1920 (9:16)
        string vf = "split[bg][fg];[bg]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=25:5[bgb];[fg]scale=1080:-2:force_original_aspect_ratio=decrease[fgs];[bgb][fgs]overlay=(W-w)/2:(H-h)/2";
        return await RunStaticFfmpegWithProgressAsync(
            ffmpegPath,
            $"-y -hide_banner -loglevel error -i \"{inputPath}\" -vf \"{vf}\" -c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -c:a copy \"{outputPath}\"",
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
        return await RunStaticFfmpegWithProgressAsync(
            ffmpegPath,
            $"-y -hide_banner -loglevel error -t 30 -i \"{inputPath}\" -vf \"fps=15,scale=iw:-1:flags=lanczos,split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse\" \"{outputPath}\"",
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
        // Reserve ~96 kbps for audio, 90% safety margin for container overhead
        double totalKbps = (targetSizeMb * 8192.0 * 0.90) / seconds;
        int audioKbps = totalKbps > 300 ? 96 : 64;
        int videoKbps = Math.Clamp((int)(totalKbps - audioKbps), 150, 20000);

        return await RunStaticFfmpegWithProgressAsync(
            ffmpegPath,
            $"-y -hide_banner -loglevel error -i \"{inputPath}\" -c:v libx264 -preset veryfast -b:v {videoKbps}k -maxrate {videoKbps}k -bufsize {videoKbps * 2}k -pix_fmt yuv420p -c:a aac -b:a {audioKbps}k -movflags +faststart \"{outputPath}\"",
            totalDuration,
            progress,
            ct);
    }

    public static async Task<bool> ExtractThumbnailAsync(string ffmpegPath, string videoPath, string imagePath)
    {
        return await RunStaticFfmpegAsync(
            ffmpegPath,
            $"-y -hide_banner -loglevel error -ss 00:00:00.2 -i \"{videoPath}\" -vframes 1 -q:v 2 \"{imagePath}\"");
    }

    public static async Task<bool> RecoverMkvToMp4Async(string ffmpegPath, string mkvPath, string mp4Path)
    {
        return await RunStaticFfmpegAsync(
            ffmpegPath,
            $"-y -hide_banner -loglevel error -i \"{mkvPath}\" -map 0 -c copy -movflags +faststart \"{mp4Path}\"");
    }

    private static async Task<bool> RunStaticFfmpegWithProgressAsync(
        string ffmpegPath,
        string arguments,
        TimeSpan totalDuration,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = $"-progress pipe:1 -nostats {arguments}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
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
            WriteDiagnosticLog($"Static ffmpeg error: {ex.Message}\nArgs: {arguments}");
            return false;
        }
    }

    private static async Task<bool> RunStaticFfmpegAsync(string ffmpegPath, string arguments)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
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
