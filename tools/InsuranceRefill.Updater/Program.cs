using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace InsuranceRefill.Updater;

internal static class Program
{
    private const string AppProcessName = "InsuranceRefill.Desktop";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length < 3 || !string.Equals(args[0], "apply", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: InsuranceRefill.Updater.exe apply <patch.zip> <install-directory> [--restart]");
                return 2;
            }
            ApplyPatch(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), args.Contains("--restart", StringComparer.OrdinalIgnoreCase));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("PATCH FAILED: " + ex.Message);
            return 1;
        }
    }

    private static void ApplyPatch(string archivePath, string installDirectory, bool restart)
    {
        if (!File.Exists(archivePath)) throw new FileNotFoundException("Patch archive was not found.", archivePath);
        if (!Directory.Exists(installDirectory)) throw new DirectoryNotFoundException("Installation directory was not found.");
        installDirectory = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(archivePath);
        var manifestEntry = archive.GetEntry("patch.json") ?? throw new InvalidDataException("patch.json is missing.");
        PatchManifest manifest;
        using (var stream = manifestEntry.Open())
            manifest = JsonSerializer.Deserialize<PatchManifest>(stream, JsonOptions) ?? throw new InvalidDataException("Patch manifest is invalid.");

        if (string.IsNullOrWhiteSpace(manifest.ToVersion) || string.IsNullOrWhiteSpace(manifest.FromVersion))
            throw new InvalidDataException("Patch versions are required.");
        var versionFile = Path.Combine(installDirectory, "app-version.txt");
        if (!File.Exists(versionFile))
            throw new InvalidDataException("Installed version marker is missing; install the current full setup before applying a patch.");
        var installedVersion = File.ReadAllText(versionFile).Trim();
        if (!installedVersion.Equals(manifest.FromVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Patch expects version {manifest.FromVersion}, but installed version is {installedVersion}.");
        if (manifest.Files.Count == 0) throw new InvalidDataException("Patch contains no file changes.");

        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validated = new List<(string Relative, string Target, ZipArchiveEntry Entry, string Hash)>();
        foreach (var item in manifest.Files)
        {
            var relative = NormalizeRelativePath(item.Path);
            if (IsProtected(relative)) throw new InvalidDataException("Patch attempts to modify protected user data: " + relative);
            if (!targets.Add(relative)) throw new InvalidDataException("Duplicate patch path: " + relative);
            if (!IsSha256(item.Sha256)) throw new InvalidDataException("Invalid SHA-256 for " + relative);
            var target = Path.GetFullPath(Path.Combine(installDirectory, relative));
            if (!target.StartsWith(installDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Path escapes installation directory: " + relative);
            var entry = archive.GetEntry("payload/" + relative.Replace('\\', '/'))
                ?? throw new InvalidDataException("Payload file is missing: " + relative);
            validated.Add((relative, target, entry, item.Sha256));
        }

        WaitForApplicationToExit();
        var updateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InsuranceRefill", "Updates", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        var stageRoot = Path.Combine(updateRoot, "staged");
        var backupRoot = Path.Combine(updateRoot, "backup");
        Directory.CreateDirectory(stageRoot);
        Directory.CreateDirectory(backupRoot);

        // Extract and verify all files before modifying the installed application.
        foreach (var item in validated)
        {
            var staged = SafeCombine(stageRoot, item.Relative);
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            using (var input = item.Entry.Open())
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(staged)));
            if (!actual.Equals(item.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Hash verification failed: " + item.Relative);
        }

        var changed = new List<(string Target, string? Backup)>();
        try
        {
            var versionBackup = SafeCombine(backupRoot, "app-version.txt");
            File.Copy(versionFile, versionBackup, overwrite: true);
            changed.Add((versionFile, versionBackup));
            foreach (var item in validated)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                string? backup = null;
                if (File.Exists(item.Target))
                {
                    backup = SafeCombine(backupRoot, item.Relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(item.Target, backup, overwrite: false);
                }
                changed.Add((item.Target, backup));
                var staged = SafeCombine(stageRoot, item.Relative);
                var tempTarget = item.Target + ".patch-new";
                File.Copy(staged, tempTarget, overwrite: true);
                File.Move(tempTarget, item.Target, overwrite: true);
            }
            File.WriteAllText(versionFile, manifest.ToVersion);
        }
        catch
        {
            for (var i = changed.Count - 1; i >= 0; i--)
            {
                var item = changed[i];
                if (item.Backup is not null && File.Exists(item.Backup))
                    File.Copy(item.Backup, item.Target, overwrite: true);
                else if (File.Exists(item.Target))
                    File.Delete(item.Target);
            }
            throw;
        }

        File.WriteAllText(Path.Combine(updateRoot, "applied.txt"),
            $"Applied {manifest.FromVersion} -> {manifest.ToVersion}{Environment.NewLine}UTC: {DateTime.UtcNow:O}{Environment.NewLine}Files: {validated.Count}");
        Console.WriteLine($"Patch {manifest.ToVersion} applied successfully. Updated files: {validated.Count}.");
        if (restart)
        {
            var exe = Path.Combine(installDirectory, "InsuranceRefill.Desktop.exe");
            if (File.Exists(exe)) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
    }

    private static void WaitForApplicationToExit()
    {
        foreach (var process in Process.GetProcessesByName(AppProcessName))
        {
            using (process)
                if (!process.WaitForExit(30_000))
                    throw new TimeoutException("Close Insurance Refill before applying the patch.");
        }
    }

    private static string NormalizeRelativePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value))
            throw new InvalidDataException("Patch paths must be relative.");
        var normalized = value.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (normalized.Split(Path.DirectorySeparatorChar).Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Unsafe relative path: " + value);
        return normalized;
    }

    private static bool IsProtected(string relative)
    {
        var parts = relative.Split(Path.DirectorySeparatorChar);
        var name = parts[^1];
        return name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase)
             || name.Equals("app-version.txt", StringComparison.OrdinalIgnoreCase)
            || name.Equals("InsuranceRefill.Updater.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("firebase-desktop.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("google-oauth-client.json", StringComparison.OrdinalIgnoreCase)
            || parts.Any(p => p.Equals("MedicalDocuments", StringComparison.OrdinalIgnoreCase)
                || p.Equals("SalesImports", StringComparison.OrdinalIgnoreCase)
                || p.Equals("Backups", StringComparison.OrdinalIgnoreCase)
                || p.Equals("Updates", StringComparison.OrdinalIgnoreCase));
    }

    private static string SafeCombine(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unsafe path in patch.");
        return full;
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private sealed class PatchManifest
    {
        public string FromVersion { get; set; } = "";
        public string ToVersion { get; set; } = "";
        public List<PatchFile> Files { get; set; } = [];
    }

    private sealed class PatchFile
    {
        public string Path { get; set; } = "";
        public string Sha256 { get; set; } = "";
    }
}