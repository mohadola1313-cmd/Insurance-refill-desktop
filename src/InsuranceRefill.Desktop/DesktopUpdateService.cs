using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace InsuranceRefill.Desktop;

internal sealed record DesktopUpdatePackage(string Version, string PatchPath);

internal sealed class DesktopUpdateService
{
    private const string Repository = "mohadola1313-cmd/Insurance-refill-desktop";
    private static readonly bool IsGoogleDriveExperimentalBuild = true;
    private static readonly HttpClient Http = CreateClient();

    internal static string GetUpdateLogPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InsuranceRefill-GoogleDrive", "Logs", "updater-check.log");

    internal static string GetUpdaterLogPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InsuranceRefill-GoogleDrive", "Logs", "updater.log");

    private static string QuoteArgument(string value) =>
        "\"" + value.Replace("\"", "\\\"") + "\"";

    internal static void WriteUpdateLog(string message)
    {
        try
        {
            var path = GetUpdateLogPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch { /* Diagnostics must never interrupt the update flow. */ }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("InsuranceRefillDesktop-Updater/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string GetInstalledVersion()
    {
        var marker = Path.Combine(AppContext.BaseDirectory, "app-version.txt");
        if (File.Exists(marker))
        {
            var value = File.ReadAllText(marker).Trim();
            if (Version.TryParse(value, out _)) return value;
        }

        return typeof(LoginWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    public async Task<DesktopUpdatePackage?> CheckAndDownloadAsync(
        string installedVersion, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!Version.TryParse(installedVersion, out var current))
            throw new InvalidOperationException("The installed application version could not be identified.");

        WriteUpdateLog($"Service: check started; installed version={installedVersion}; channel={(IsGoogleDriveExperimentalBuild ? "google-drive" : "production")}.");
        progress?.Report("Checking the latest update for this installation...");

        var releasesUrl = IsGoogleDriveExperimentalBuild
            ? $"https://api.github.com/repos/{Repository}/releases?per_page=100"
            : $"https://api.github.com/repos/{Repository}/releases/latest";
        using var releaseResponse = await Http.GetAsync(
            releasesUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        WriteUpdateLog($"Service: GitHub release API responded {(int)releaseResponse.StatusCode} {releaseResponse.StatusCode}.");
        if (releaseResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("No update release is available for this installation channel.");
        releaseResponse.EnsureSuccessStatusCode();

        await using var releaseStream = await releaseResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var releaseDocument = await JsonDocument.ParseAsync(releaseStream, cancellationToken: cancellationToken);
        JsonElement root;
        if (IsGoogleDriveExperimentalBuild)
        {
            var candidates = releaseDocument.RootElement.EnumerateArray()
                .Where(item => item.TryGetProperty("prerelease", out var pre) && pre.GetBoolean())
                .Where(item => item.TryGetProperty("tag_name", out var tagValue)
                    && (tagValue.GetString() ?? "").StartsWith("google-drive-v", StringComparison.OrdinalIgnoreCase))
                .Select(item => new
                {
                    Release = item,
                    VersionText = item.GetProperty("tag_name").GetString()!["google-drive-v".Length..]
                })
                .Where(item => Version.TryParse(item.VersionText, out _))
                .OrderByDescending(item => Version.Parse(item.VersionText))
                .ToList();
            if (candidates.Count == 0)
                throw new InvalidOperationException("No Google Drive pre-release is available yet.");
            root = candidates[0].Release;
        }
        else
        {
            root = releaseDocument.RootElement;
        }

        var tagName = root.GetProperty("tag_name").GetString()
            ?? throw new InvalidDataException("The published release has no version tag.");
        var versionText = IsGoogleDriveExperimentalBuild
            ? tagName["google-drive-v".Length..]
            : tagName.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var latest))
            throw new InvalidDataException("The published release version is invalid.");
        WriteUpdateLog($"Service: latest published version={latest}; installed={current}.");
        if (latest <= current)
        {
            WriteUpdateLog("Service: no update required.");
            return null;
        }

        var trackPrefix = IsGoogleDriveExperimentalBuild ? "GoogleDrive-" : "";
        var patchName = $"InsuranceRefill-Patch-{trackPrefix}{installedVersion}-to-{latest}.zip";
        var checksumName = patchName + ".sha256";
        var assets = root.GetProperty("assets").EnumerateArray().ToDictionary(
            item => item.GetProperty("name").GetString() ?? "",
            item => item.GetProperty("browser_download_url").GetString() ?? "",
            StringComparer.OrdinalIgnoreCase);

        if (!assets.TryGetValue(patchName, out var patchUrl) || string.IsNullOrWhiteSpace(patchUrl))
            throw new InvalidOperationException(
                $"Version {latest} is published, but there is no direct patch from {installedVersion}. " +
                "Install the required intermediate version first, then check again.");
        if (!assets.TryGetValue(checksumName, out var checksumUrl) || string.IsNullOrWhiteSpace(checksumUrl))
            throw new InvalidDataException("The update release is missing its SHA-256 verification file.");

        var downloadDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InsuranceRefill-GoogleDrive", "Updates", "Downloads");
        Directory.CreateDirectory(downloadDirectory);
        // Every check gets isolated filenames. A previous package may still be open by
        // Explorer, antivirus, or another updater process; never overwrite that file.
        var uniqueSuffix = Guid.NewGuid().ToString("N");
        var patchPath = Path.Combine(downloadDirectory,
            Path.GetFileNameWithoutExtension(patchName) + "-" + uniqueSuffix + ".zip");
        var temporaryPath = patchPath + ".download";
        var stage = "preparing a unique download file";
        WriteUpdateLog($"Service: update {latest} is newer; preparing patch download.");

        try
        {
            stage = "downloading the patch";
            WriteUpdateLog("Service: downloading patch asset.");
            progress?.Report($"Downloading version {latest}...");
            using var patchResponse = await Http.GetAsync(patchUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            patchResponse.EnsureSuccessStatusCode();
            await using (var input = await patchResponse.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            stage = "downloading the checksum";
            WriteUpdateLog("Service: downloading SHA-256 checksum.");
            progress?.Report("Verifying the downloaded patch...");
            var checksumText = await Http.GetStringAsync(checksumUrl, cancellationToken);
            var expectedHash = checksumText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (expectedHash is null || expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
                throw new InvalidDataException("The release SHA-256 value is invalid.");

            stage = "verifying the patch checksum";
            WriteUpdateLog("Service: verifying SHA-256 checksum.");
            await using var verifyStream = File.OpenRead(temporaryPath);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, cancellationToken));
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update failed SHA-256 verification. No application files were changed.");
            verifyStream.Close();

            stage = "finalizing the verified download";
            WriteUpdateLog("Service: checksum verified; finalizing patch file.");
            File.Move(temporaryPath, patchPath);
            WriteUpdateLog($"Service: patch {latest} downloaded and verified successfully.");
            progress?.Report($"Version {latest} downloaded and verified.");
            return new DesktopUpdatePackage(latest.ToString(), patchPath);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
            try { if (File.Exists(patchPath)) File.Delete(patchPath); } catch { }
            WriteUpdateLog($"Service ERROR while {stage}: {ex}");
            throw new IOException($"Update failed while {stage}: {ex.Message}", ex);
        }
    }

    public void LaunchUpdater(DesktopUpdatePackage package)
    {
        var installDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        var updaterPath = Path.Combine(installDirectory,
            IsGoogleDriveExperimentalBuild ? "InsuranceRefill.GoogleDrive.Updater.exe" : "InsuranceRefill.Updater.exe");
        var scriptPath = Path.Combine(installDirectory, "Apply-Patch.ps1");
        var logPath = GetUpdaterLogPath();

        if (!File.Exists(updaterPath))
            throw new FileNotFoundException(
                "The standalone updater is missing. Reinstall the current full setup before using in-app updates.",
                updaterPath);
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException(
                "The update launcher script is missing. Reinstall the current full setup before using in-app updates.",
                scriptPath);
        if (!File.Exists(package.PatchPath))
            throw new FileNotFoundException("The downloaded update package is missing.", package.PatchPath);

        var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershellPath = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershellPath))
            powershellPath = "powershell.exe";

        var arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "
            + QuoteArgument(scriptPath)
            + " -PatchPath " + QuoteArgument(package.PatchPath)
            + " -UpdaterPath " + QuoteArgument(updaterPath)
            + " -LogPath " + QuoteArgument(logPath)
            + " -NoPause";

        WriteUpdateLog("Launch: preparing PowerShell update handoff.");
        WriteUpdateLog("Launch: updater=" + updaterPath);
        WriteUpdateLog("Launch: patch=" + package.PatchPath);
        WriteUpdateLog("Launch: install directory=" + installDirectory);
        WriteUpdateLog("Launch: updater log=" + logPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = powershellPath,
            Arguments = arguments,
            WorkingDirectory = installDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        var process = Process.Start(startInfo);
        if (process is null)
            throw new InvalidOperationException("Windows could not start the elevated update launcher.");

        WriteUpdateLog("Launch: elevated update launcher started; process id=" + process.Id + ".");
    }
}
