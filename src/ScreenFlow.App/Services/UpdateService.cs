using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace ScreenFlow.App.Services;

public sealed record UpdateInfo(
    Version LatestVersion,
    string TagName,
    string ReleaseNotes,
    string? SetupUrl,
    string? PortableUrl);

public static class UpdateService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/peexthree/record/releases/latest";

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(1, 3, 0);
        }
    }

    public static bool IsInstalledMode =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public static async Task<UpdateInfo?> CheckForUpdatesAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenFlow-Updater/1.3");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var json = await http.GetStringAsync(LatestReleaseApi);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tagName = root.GetProperty("tag_name").GetString() ?? "0.0.0";
        string cleanVer = tagName.TrimStart('v', 'V').Split('-')[0];
        if (!Version.TryParse(cleanVer, out var latest))
            return null;

        if (latest <= CurrentVersion)
            return null;

        string notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
        string? setupUrl = null;
        string? portableUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? "";
                string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                    setupUrl = url;
                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && name.Contains("Portable", StringComparison.OrdinalIgnoreCase))
                    portableUrl = url;
            }
        }

        return new UpdateInfo(latest, tagName, notes, setupUrl, portableUrl);
    }

    public static async Task<bool> DownloadAndInstallAsync(UpdateInfo info, IProgress<double>? progress = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenFlow-Updater/1.3");

        if (IsInstalledMode && !string.IsNullOrEmpty(info.SetupUrl))
        {
            string setupPath = Path.Combine(Path.GetTempPath(), $"ScreenFlow_Setup_{info.TagName}.exe");
            await DownloadFileAsync(http, info.SetupUrl, setupPath, progress);

            Process.Start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true
            });
            return true;
        }

        if (!string.IsNullOrEmpty(info.PortableUrl))
        {
            string zipPath = Path.Combine(Path.GetTempPath(), $"ScreenFlow_Portable_{info.TagName}.zip");
            string extractDir = Path.Combine(Path.GetTempPath(), $"ScreenFlow_Update_{Guid.NewGuid():N}");
            await DownloadFileAsync(http, info.PortableUrl, zipPath, progress);

            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            string appDir = AppContext.BaseDirectory.TrimEnd('\\');
            string exePath = Path.Combine(appDir, "ScreenFlow.exe");
            string cmdPath = Path.Combine(Path.GetTempPath(), $"screenflow_update_{Guid.NewGuid():N}.cmd");
            int currentPid = Environment.ProcessId;

            string script = $"""
                @echo off
                :waitloop
                tasklist /FI "PID eq {currentPid}" 2>NUL | find /I "{currentPid}" >NUL
                if not errorlevel 1 (
                    timeout /t 1 /nobreak >nul
                    goto waitloop
                )
                xcopy "{extractDir}\*" "{appDir}\" /E /Y /I >nul
                start "" "{exePath}"
                rmdir /s /q "{extractDir}" >nul 2>&1
                del "{zipPath}" >nul 2>&1
                del "%~f0"
                """;
            File.WriteAllText(cmdPath, script);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{cmdPath}\"",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            });
            return true;
        }

        return false;
    }

    private static async Task DownloadFileAsync(HttpClient http, string url, string destPath, IProgress<double>? progress)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = File.Create(destPath);

        byte[] buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await src.ReadAsync(buffer)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read));
            readTotal += read;
            if (totalBytes is > 0)
            {
                progress?.Report((double)readTotal / totalBytes.Value);
            }
        }
        progress?.Report(1.0);
    }
}
