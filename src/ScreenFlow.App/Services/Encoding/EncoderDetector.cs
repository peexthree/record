using System.Diagnostics;
using System.IO;
using ScreenFlow.App.Models;

namespace ScreenFlow.App.Services.Encoding;

public static class EncoderDetector
{
    public static string? FindFfmpegPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
            @"C:\ffmpeg\bin\ffmpeg.exe"
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        // Search PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (File.Exists(full))
                return full;
        }

        return null;
    }

    public static async Task<string> ResolveEncoderAsync(string ffmpegPath, VideoEncoderOption requested)
    {
        if (requested == VideoEncoderOption.X264)
            return "libx264";

        if (requested == VideoEncoderOption.Nvenc)
            return await TestEncoderAsync(ffmpegPath, "h264_nvenc") ? "h264_nvenc" : "libx264";

        if (requested == VideoEncoderOption.Amf)
            return await TestEncoderAsync(ffmpegPath, "h264_amf") ? "h264_amf" : "libx264";

        if (requested == VideoEncoderOption.QuickSync)
            return await TestEncoderAsync(ffmpegPath, "h264_qsv") ? "h264_qsv" : "libx264";

        // Auto: try NVENC -> AMF -> QuickSync -> x264
        foreach (var hw in new[] { "h264_nvenc", "h264_amf", "h264_qsv" })
        {
            if (await TestEncoderAsync(ffmpegPath, hw))
                return hw;
        }

        return "libx264";
    }

    private static async Task<bool> TestEncoderAsync(string ffmpegPath, string encoderName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.04", "-c:v", encoderName, "-f", "null", "-" })
                psi.ArgumentList.Add(a);

            using var proc = new Process { StartInfo = psi };

            proc.Start();
            using var cts = new CancellationTokenSource(3000);
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
