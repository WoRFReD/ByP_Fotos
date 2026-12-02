using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace AsistenteFotosAndroid.Services;

public class OtaReleaseInfo
{
    public string TagName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = "ByP_Fotos.exe";
    public long SizeBytes { get; set; }
    public bool IsNewer { get; set; }
}

public class OtaUpdateService
{
    public const string RepoOwner = "WoRFReD";
    public const string RepoName = "ByP_Fotos";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ByP-Fotos-App");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.v3+json");
        return client;
    }

    public async Task<OtaReleaseInfo?> CheckLatestReleaseAsync(string currentVersion)
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseApiUrl);
            if (!response.IsSuccessStatusCode)
                return null;

            string json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "") : "";
            string title = root.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? $"B&P {tagName}") : $"B&P {tagName}";
            string notes = root.TryGetProperty("body", out var bodyProp) ? (bodyProp.GetString() ?? "Nueva actualización disponible en GitHub.") : "Nueva actualización disponible en GitHub.";

            string downloadUrl = "";
            string fileName = "ByP_Fotos.exe";
            long sizeBytes = 0;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string assetName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? (urlProp.GetString() ?? "") : "";
                        fileName = assetName;
                        sizeBytes = asset.TryGetProperty("size", out var szProp) ? szProp.GetInt64() : 0;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
                return null;

            return new OtaReleaseInfo
            {
                TagName = tagName,
                Title = title,
                ReleaseNotes = notes,
                DownloadUrl = downloadUrl,
                FileName = fileName,
                SizeBytes = sizeBytes,
                IsNewer = IsVersionGreater(tagName, currentVersion)
            };
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> DownloadUpdateExeAsync(
        string downloadUrl,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        try
        {
            using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("ByP-Fotos-App");

            using var response = await downloadClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            string tempFile = Path.Combine(Path.GetTempPath(), $"ByP_Fotos_update_{Guid.NewGuid():N}.exe");

            await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
            await using var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            byte[] buffer = new byte[81920];
            long totalRead = 0;
            int bytesRead;

            while ((bytesRead = await contentStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                totalRead += bytesRead;
                if (totalBytes > 0)
                {
                    progress?.Report((double)totalRead / totalBytes * 100.0);
                }
            }

            await fileStream.FlushAsync(ct);
            return tempFile;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces the currently running ByP_Fotos.exe with the downloaded update and relaunches it cleanly.
    /// </summary>
    public static bool ApplyUpdateAndRestart(string downloadedExePath)
    {
        try
        {
            string? currentExePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(downloadedExePath))
                return false;

            string updaterBat = Path.Combine(Path.GetTempPath(), $"byp_updater_{Guid.NewGuid():N}.bat");
            int currentPid = Environment.ProcessId;

            string script = $@"@echo off
timeout /t 1 /nobreak >nul
:waitloop
tasklist /FI ""PID eq {currentPid}"" 2>NUL | find /I ""{currentPid}"" >NUL
if ""%ERRORLEVEL%""==""0"" (
    timeout /t 1 /nobreak >nul
    goto waitloop
)
copy /y ""{downloadedExePath}"" ""{currentExePath}"" >nul
del /f /q ""{downloadedExePath}"" >nul 2>&1
start """" ""{currentExePath}""
del /f /q ""%~f0"" >nul 2>&1
";

            File.WriteAllText(updaterBat, script);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{updaterBat}\"\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsVersionGreater(string remoteTag, string currentVersion)
    {
        string cleanRemote = remoteTag.TrimStart('v', 'V').Trim();
        string cleanCurrent = currentVersion.TrimStart('v', 'V').Trim();

        int[] remoteParts = cleanRemote.Split('.').Select(p => int.TryParse(p, out int n) ? n : 0).ToArray();
        int[] currentParts = cleanCurrent.Split('.').Select(p => int.TryParse(p, out int n) ? n : 0).ToArray();

        int max = Math.Max(remoteParts.Length, currentParts.Length);
        for (int i = 0; i < max; i++)
        {
            int r = i < remoteParts.Length ? remoteParts[i] : 0;
            int c = i < currentParts.Length ? currentParts[i] : 0;
            if (r > c) return true;
            if (r < c) return false;
        }
        return false;
    }
}
