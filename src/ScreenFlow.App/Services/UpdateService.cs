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
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenFlow-Updater/1.6");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        try
        {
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
                    if (!IsTrustedGitHubUrl(url))
                        continue;

                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                        setupUrl = url;
                    else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && name.Contains("Portable", StringComparison.OrdinalIgnoreCase))
                        portableUrl = url;
                }
            }

            return new UpdateInfo(latest, tagName, notes, setupUrl, portableUrl);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw;
        }
        catch
        {
            // Fallback: use github.com/releases/latest redirect (no 60/hr API rate limit)
            return await CheckViaWebRedirectAsync();
        }
    }

    private static async Task<UpdateInfo?> CheckViaWebRedirectAsync()
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenFlow-Updater/1.6");

        using var resp = await http.GetAsync("https://github.com/peexthree/record/releases/latest");
        if (resp.Headers.Location == null)
            return null;

        string loc = resp.Headers.Location.ToString();
        int idx = loc.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        string tagName = loc[(idx + 5)..].Trim('/');
        string cleanVer = tagName.TrimStart('v', 'V').Split('-')[0];
        if (!Version.TryParse(cleanVer, out var latest) || latest <= CurrentVersion)
            return null;

        string setupUrl = $"https://github.com/peexthree/record/releases/download/{tagName}/ScreenFlow_Setup_{tagName}.exe";
        string portableUrl = $"https://github.com/peexthree/record/releases/download/{tagName}/ScreenFlow_Portable_{tagName}.zip";
        string notes = await TryFetchChangelogSectionAsync(tagName, cleanVer)
            ?? $"Доступна новая версия ScreenFlow {tagName}.";
        return new UpdateInfo(latest, tagName, notes, setupUrl, portableUrl);
    }

    private static async Task<string?> TryFetchChangelogSectionAsync(string tagName, string cleanVer)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenFlow-Updater/1.6");
            string rawUrl = $"https://raw.githubusercontent.com/peexthree/record/{tagName}/CHANGELOG.md";
            string md = await http.GetStringAsync(rawUrl);
            string marker = $"## [{cleanVer}]";
            int start = md.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;

            int nextSection = md.IndexOf("\n## [", start + marker.Length, StringComparison.Ordinal);
            string section = nextSection > start ? md[start..nextSection] : md[start..];
            return section.Trim().TrimEnd('-').Trim();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTrustedGitHubUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> DownloadAndInstallAsync(UpdateInfo info, IProgress<double>? progress = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenFlow-Updater/1.3");

        if (IsInstalledMode && !string.IsNullOrEmpty(info.SetupUrl))
        {
            string setupPath = Path.Combine(Path.GetTempPath(), $"ScreenFlow_Setup_{info.TagName}.exe");
            await DownloadFileAsync(http, info.SetupUrl, setupPath, progress);

            string exePath = Path.Combine(AppContext.BaseDirectory.TrimEnd('\\'), "ScreenFlow.exe");
            int currentPid = Environment.ProcessId;

            string psSetupScript = """
                $pidToWait = [int]$env:SF_PID
                $setup = $env:SF_SETUP
                $exe = $env:SF_EXE
                while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 250 }
                $p = Start-Process -FilePath $setup -ArgumentList '/SILENT','/CLOSEAPPLICATIONS' -PassThru -Wait
                if (Test-Path $exe) { Start-Process -FilePath $exe }
                Remove-Item -Path $setup -Force -ErrorAction SilentlyContinue
                """;

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psSetupScript);

            psi.Environment["SF_PID"] = currentPid.ToString();
            psi.Environment["SF_SETUP"] = setupPath;
            psi.Environment["SF_EXE"] = exePath;

            Process.Start(psi);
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
            int currentPid = Environment.ProcessId;

            // Use PowerShell with environment variables to avoid cmd.exe command injection on special path chars
            string psScript = """
                $pidToWait = [int]$env:SF_PID
                $src = $env:SF_SRC
                $dst = $env:SF_DST
                $exe = $env:SF_EXE
                $zip = $env:SF_ZIP
                while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 300 }
                Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force
                Start-Process -FilePath $exe
                Remove-Item -Path $src -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -Path $zip -Force -ErrorAction SilentlyContinue
                """;

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psScript);

            psi.Environment["SF_PID"] = currentPid.ToString();
            psi.Environment["SF_SRC"] = extractDir;
            psi.Environment["SF_DST"] = appDir;
            psi.Environment["SF_EXE"] = exePath;
            psi.Environment["SF_ZIP"] = zipPath;

            Process.Start(psi);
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
