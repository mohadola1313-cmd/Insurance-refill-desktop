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
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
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

        progress?.Report("Checking the latest published release...");
        using var releaseResponse = await Http.GetAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (releaseResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("No public update release is available yet.");
        releaseResponse.EnsureSuccessStatusCode();

        await using var releaseStream = await releaseResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var release = await JsonDocument.ParseAsync(releaseStream, cancellationToken: cancellationToken);
        var root = release.RootElement;
        var tag = root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V')
            ?? throw new InvalidDataException("The published release has no version tag.");
        if (!Version.TryParse(tag, out var latest))
            throw new InvalidDataException("The published release version is invalid.");
        if (latest <= current) return null;

        var patchName = $"InsuranceRefill-Patch-{installedVersion}-to-{tag}.zip";
        var checksumName = patchName + ".sha256";
        var assets = root.GetProperty("assets").EnumerateArray().ToDictionary(
            item => item.GetProperty("name").GetString() ?? "",
            item => item.GetProperty("browser_download_url").GetString() ?? "",
            StringComparer.OrdinalIgnoreCase);

        if (!assets.TryGetValue(patchName, out var patchUrl) || string.IsNullOrWhiteSpace(patchUrl))
            throw new InvalidOperationException(
                $"Version {tag} is published, but there is no direct patch from {installedVersion}. " +
                "Install the required intermediate version first, then check again.");
        if (!assets.TryGetValue(checksumName, out var checksumUrl) || string.IsNullOrWhiteSpace(checksumUrl))
            throw new InvalidDataException("The update release is missing its SHA-256 verification file.");

        var downloadDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InsuranceRefill", "Updates", "Downloads");
        Directory.CreateDirectory(downloadDirectory);
        var patchPath = Path.Combine(downloadDirectory, patchName);
        var temporaryPath = patchPath + ".download";

        progress?.Report($"Downloading version {tag}...");
        try
        {
            using var patchResponse = await Http.GetAsync(patchUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            patchResponse.EnsureSuccessStatusCode();
            await using (var input = await patchResponse.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            progress?.Report("Verifying the downloaded patch...");
            var checksumText = await Http.GetStringAsync(checksumUrl, cancellationToken);
            var expectedHash = checksumText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (expectedHash is null || expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
                throw new InvalidDataException("The release SHA-256 value is invalid.");

            await using var verifyStream = File.OpenRead(temporaryPath);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, cancellationToken));
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded update failed SHA-256 verification. No application files were changed.");

            File.Move(temporaryPath, patchPath, overwrite: true);
            progress?.Report($"Version {tag} downloaded and verified.");
            return new DesktopUpdatePackage(tag, patchPath);
        }
        catch
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            throw;
        }
    }

    public void LaunchUpdater(DesktopUpdatePackage package)
    {
        var installDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        var updaterPath = Path.Combine(installDirectory, "InsuranceRefill.Updater.exe");
        if (!File.Exists(updaterPath))
            throw new FileNotFoundException(
                "The standalone updater is missing. Reinstall the current full setup before using in-app updates.",
                updaterPath);
        if (!File.Exists(package.PatchPath))
            throw new FileNotFoundException("The downloaded update package is missing.", package.PatchPath);

        var start = new ProcessStartInfo
        {
            FileName = updaterPath,
            Arguments = $"apply \"{package.PatchPath}\" \"{installDirectory}\" --restart",
            WorkingDirectory = installDirectory,
            UseShellExecute = true,
            Verb = "runas"
        };
        var process = Process.Start(start);
        if (process is null)
            throw new InvalidOperationException("Windows could not start the patch updater.");
    }
}
