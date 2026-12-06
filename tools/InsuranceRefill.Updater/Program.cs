using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Security.Principal;
using System.Windows.Forms;

namespace InsuranceRefill.Updater;

internal static class Program
{
    private const string AppProcessName = "InsuranceRefill.Desktop";
    private const string UpdaterVersion = "2.1.0";
#if GOOGLE_DRIVE_VERSION
    private const string ExpectedPatchTrack = "google-drive";
    private const string ExpectedProductId = "InsuranceRefill.Desktop.GoogleDrive";
#else
    private const string ExpectedPatchTrack = "production";
    private const string ExpectedProductId = "InsuranceRefill.Desktop";
#endif
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static bool _showDialogs = true;
    private static string _logPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InsuranceRefill-GoogleDrive", "Logs", "updater.log");

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr window, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(UpdaterVersion);
                return 0;
            }

            for (var i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], "--log", StringComparison.OrdinalIgnoreCase))
                    _logPath = args[i + 1];

            _showDialogs = !args.Contains("--no-dialog", StringComparer.OrdinalIgnoreCase);
            WriteLog("Updater process started.");
            WriteLog("Updater version: " + UpdaterVersion + "; assembly: " +
                (typeof(Program).Assembly.GetName().Version?.ToString() ?? "(unknown)"));
            WriteLog("Process path: " + (Environment.ProcessPath ?? "(unknown)"));
            WriteLog("Working directory: " + Environment.CurrentDirectory);
            WriteLog("Arguments: " + string.Join(" ", args));

            if (args.Length == 0
                || string.Equals(args[0], "--interactive", StringComparison.OrdinalIgnoreCase)
                || string.Equals(args[0], "--interactive-elevated", StringComparison.OrdinalIgnoreCase))
            {
                var alreadyElevated = IsAdministrator();
                var elevatedRelaunch = args.Contains("--interactive-elevated", StringComparer.OrdinalIgnoreCase);
                if (!alreadyElevated)
                {
                    if (elevatedRelaunch)
                        throw new InvalidOperationException("Windows did not grant administrator permissions to the updater.");

                    var executable = Environment.ProcessPath
                        ?? throw new InvalidOperationException("Could not locate the updater executable for elevation.");
                    var startInfo = new ProcessStartInfo(executable)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = AppContext.BaseDirectory
                    };
                    startInfo.ArgumentList.Add("--interactive-elevated");
                    Process.Start(startInfo);
                    WriteLog("Interactive updater relaunched with administrator permissions.");
                    return 0;
                }

                using var dialog = new OpenFileDialog
                {
                    Title = "Select Insurance Refill update patch",
                    Filter = "Insurance Refill patch (*.zip)|*.zip",
                    CheckFileExists = true,
                    Multiselect = false
                };
                if (dialog.ShowDialog() != DialogResult.OK)
                {
                    WriteLog("Interactive update cancelled before any files were changed.");
                    return 0;
                }

                WriteLog("Interactive patch selected: " + dialog.FileName);
                ApplyPatch(dialog.FileName, AppContext.BaseDirectory, restart: true);
                WriteLog("Interactive update completed successfully.");
                return 0;
            }

            if (args.Length < 3 || !string.Equals(args[0], "apply", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Usage: InsuranceRefill.Updater.exe apply <patch.zip> <install-directory> [--restart] [--log <path>]");

            var archivePath = Path.GetFullPath(args[1]);
            var installDirectory = Path.GetFullPath(args[2]);
            var restart = args.Contains("--restart", StringComparer.OrdinalIgnoreCase);
            ApplyPatch(archivePath, installDirectory, restart);
            WriteLog("Updater completed successfully.");
            return 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            WriteLog("Administrator permission request was cancelled by the user.");
            return 0;
        }
        catch (Exception ex)
        {
            WriteLog("FATAL UPDATE ERROR: " + ex);
            try
            {
                if (_showDialogs) MessageBoxW(IntPtr.Zero,
                    "Insurance Refill could not complete the update." + Environment.NewLine + Environment.NewLine +
                    ex.Message + Environment.NewLine + Environment.NewLine +
                    "Diagnostic log:" + Environment.NewLine + _logPath,
                    "Insurance Refill update failed", 0x10);
            }
            catch { }
            return 1;
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void WriteLog(string message)
    {
        var line = "[" + DateTimeOffset.Now.ToString("O") + "] " + message;
        try
        {
            var directory = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            File.AppendAllText(_logPath, line + Environment.NewLine);
        }
        catch (Exception logError)
        {
            try
            {
                var fallback = Path.Combine(Path.GetTempPath(), "InsuranceRefill-updater-fallback.log");
                File.AppendAllText(fallback, line + Environment.NewLine +
                    "LOG WRITE ERROR: " + logError + Environment.NewLine);
                _logPath = fallback;
            }
            catch { }
        }
    }

    private static void ApplyPatch(string archivePath, string installDirectory, bool restart)
    {
        WriteLog("Stage: validating patch arguments.");
        if (!File.Exists(archivePath)) throw new FileNotFoundException("Patch archive was not found.", archivePath);
        if (!Directory.Exists(installDirectory)) throw new DirectoryNotFoundException("Installation directory was not found.");
        installDirectory = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        WriteLog("Patch archive: " + archivePath);
        WriteLog("Installation directory: " + installDirectory);

        WriteLog("Stage: opening patch archive and reading manifest.");
        using var archive = ZipFile.OpenRead(archivePath);
        var manifestEntry = archive.GetEntry("patch.json") ?? throw new InvalidDataException("patch.json is missing.");
        PatchManifest manifest;
        using (var stream = manifestEntry.Open())
            manifest = JsonSerializer.Deserialize<PatchManifest>(stream, JsonOptions)
                ?? throw new InvalidDataException("Patch manifest is invalid.");

        if (!string.Equals(manifest.Track, ExpectedPatchTrack, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(manifest.ProductId, ExpectedProductId, StringComparison.Ordinal))
            throw new InvalidDataException("This patch belongs to a different Insurance Refill product/update channel. No files were changed.");

        if (string.IsNullOrWhiteSpace(manifest.ToVersion) || string.IsNullOrWhiteSpace(manifest.FromVersion))
            throw new InvalidDataException("Patch versions are required.");
        var versionFile = Path.Combine(installDirectory, "app-version.txt");
        if (!File.Exists(versionFile))
            throw new InvalidDataException("Installed version marker is missing; install the current full setup before applying a patch.");
        var installedVersion = File.ReadAllText(versionFile).Trim();
        WriteLog("Manifest version: " + manifest.FromVersion + " -> " + manifest.ToVersion +
            "; installed version: " + installedVersion);
        if (!installedVersion.Equals(manifest.FromVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Patch expects version " + manifest.FromVersion +
                ", but installed version is " + installedVersion + ".");
        if (manifest.Files.Count == 0) throw new InvalidDataException("Patch contains no file changes.");

        WriteLog("Stage: validating " + manifest.Files.Count + " payload entries.");
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validated = new List<(string Relative, string Target, ZipArchiveEntry Entry, string Hash)>();
        foreach (var item in manifest.Files)
        {
            var relative = NormalizeRelativePath(item.Path);
            if (IsProtected(relative))
                throw new InvalidDataException("Patch attempts to modify protected application or user data: " + relative);
            if (!targets.Add(relative)) throw new InvalidDataException("Duplicate patch path: " + relative);
            if (!IsSha256(item.Sha256)) throw new InvalidDataException("Invalid SHA-256 for " + relative);
            var target = Path.GetFullPath(Path.Combine(installDirectory, relative));
            if (!target.StartsWith(installDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Path escapes installation directory: " + relative);
            var entry = archive.GetEntry("payload/" + relative.Replace('\\', '/'))
                ?? throw new InvalidDataException("Payload file is missing: " + relative);
            validated.Add((relative, target, entry, item.Sha256));
        }

        WriteLog("Stage: waiting for the desktop application to exit.");
        WaitForApplicationToExit();

        var updateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InsuranceRefill-GoogleDrive", "Updates", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        var stageRoot = Path.Combine(updateRoot, "staged");
        var backupRoot = Path.Combine(updateRoot, "backup");
        Directory.CreateDirectory(stageRoot);
        Directory.CreateDirectory(backupRoot);
        WriteLog("Update workspace: " + updateRoot);

        WriteLog("Stage: extracting and verifying all payload files before changing the installation.");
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
            WriteLog("Verified payload: " + item.Relative);
        }

        var changed = new List<(string Target, string? Backup)>();
        try
        {
            WriteLog("Stage: backing up current version marker and applying files.");
            var versionBackup = SafeCombine(backupRoot, "app-version.txt");
            RetryFileOperation(() => File.Copy(versionFile, versionBackup, overwrite: true),
                "backing up the installed version marker", versionFile);
            changed.Add((versionFile, versionBackup));

            foreach (var item in validated)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                string? backup = null;
                if (File.Exists(item.Target))
                {
                    WaitForExclusiveFileAccess(item.Target, "reading the current file before backup");
                    backup = SafeCombine(backupRoot, item.Relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    RetryFileOperation(() => File.Copy(item.Target, backup, overwrite: false),
                        "backing up " + item.Relative, item.Target);
                }

                changed.Add((item.Target, backup));
                var staged = SafeCombine(stageRoot, item.Relative);
                var tempTarget = item.Target + ".patch-new-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(staged, tempTarget, overwrite: false);
                    WaitForExclusiveFileAccess(item.Target, "replacing " + item.Relative);
                    RetryFileOperation(() => File.Move(tempTarget, item.Target, overwrite: true),
                        "installing " + item.Relative, item.Target);
                    WriteLog("Installed: " + item.Relative);
                }
                finally
                {
                    try { if (File.Exists(tempTarget)) File.Delete(tempTarget); } catch { }
                }
            }

            RetryFileOperation(() => File.WriteAllText(versionFile, manifest.ToVersion),
                "updating the installed version marker", versionFile);
            WriteLog("Version marker updated to " + manifest.ToVersion + ".");
        }
        catch (Exception applyError)
        {
            WriteLog("Apply failed. Starting rollback: " + applyError);
            var rollbackErrors = new List<Exception>();
            for (var i = changed.Count - 1; i >= 0; i--)
            {
                var item = changed[i];
                try
                {
                    WaitForExclusiveFileAccess(item.Target, "restoring " + Path.GetFileName(item.Target), 60_000);
                    if (item.Backup is not null && File.Exists(item.Backup))
                        RetryFileOperation(() => File.Copy(item.Backup, item.Target, overwrite: true),
                            "restoring backup for " + Path.GetFileName(item.Target), item.Target);
                    else if (File.Exists(item.Target))
                        RetryFileOperation(() => File.Delete(item.Target),
                            "removing incomplete new file " + Path.GetFileName(item.Target), item.Target);
                }
                catch (Exception rollbackError)
                {
                    rollbackErrors.Add(rollbackError);
                    WriteLog("ROLLBACK ERROR for " + item.Target + ": " + rollbackError);
                }
            }

            if (rollbackErrors.Count > 0)
                throw new AggregateException(
                    "Patch application failed and one or more rollback operations also failed. Original backups were preserved in: " + backupRoot,
                    new[] { applyError }.Concat(rollbackErrors));

            WriteLog("Rollback completed successfully. The installed version was restored.");
            throw;
        }

        File.WriteAllText(Path.Combine(updateRoot, "applied.txt"),
            "Applied " + manifest.FromVersion + " -> " + manifest.ToVersion + Environment.NewLine +
            "UTC: " + DateTime.UtcNow.ToString("O") + Environment.NewLine +
            "Files: " + validated.Count);
        WriteLog("SUCCESS: patch " + manifest.ToVersion + " applied. Updated files: " + validated.Count + ".");

        if (restart)
        {
            var exe = Path.Combine(installDirectory, "InsuranceRefill.Desktop.exe");
            if (!File.Exists(exe))
                throw new FileNotFoundException("Patch was applied, but the desktop executable is missing.", exe);
            WriteLog("Stage: restarting application: " + exe);
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = installDirectory });
            WriteLog("Restart process launched.");
        }
    }

    private static void WaitForApplicationToExit()
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var quietSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            var processes = Process.GetProcessesByName(AppProcessName);
            if (processes.Length == 0)
            {
                if (DateTime.UtcNow - quietSince >= TimeSpan.FromMilliseconds(1500))
                {
                    WriteLog("Desktop process list remained clear for 1.5 seconds.");
                    return;
                }
                Thread.Sleep(250);
                continue;
            }

            quietSince = DateTime.UtcNow;
            foreach (var process in processes)
            {
                using (process)
                {
                    WriteLog("Waiting for desktop process id " + process.Id + ".");
                    if (!process.WaitForExit(1000))
                        WriteLog("Desktop process " + process.Id + " is still running.");
                    else
                        WriteLog("Desktop process " + process.Id + " has exited.");
                }
            }
            Thread.Sleep(250);
        }

        throw new TimeoutException("Insurance Refill is still running. Close the application and retry the update.");
    }

    private static void WaitForExclusiveFileAccess(string path, string operation, int timeoutMilliseconds = 60_000)
    {
        if (!File.Exists(path)) return;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        var nextLog = DateTime.UtcNow;
        Exception? lastError = null;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                WriteLog("File is exclusively accessible for " + operation + ": " + path);
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }

            if (DateTime.UtcNow >= nextLog)
            {
                WriteLog("Waiting for file lock to clear before " + operation + ": " + path);
                nextLog = DateTime.UtcNow.AddSeconds(5);
            }
            Thread.Sleep(300);
        }

        throw new IOException("Timed out waiting for the file to become available for " + operation +
            ". Close any program using it and retry: " + path, lastError);
    }

    private static void RetryFileOperation(Action operation, string description, string targetPath, int timeoutMilliseconds = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        Exception? lastError = null;
        var attempt = 0;
        while (DateTime.UtcNow < deadline)
        {
            attempt++;
            try
            {
                operation();
                if (attempt > 1) WriteLog("File operation succeeded after " + attempt + " attempts: " + description);
                return;
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }
            Thread.Sleep(300);
        }

        throw new IOException("Could not complete file operation after " + attempt +
            " attempts while " + description + ". Target: " + targetPath, lastError);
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
        var runningUpdater = Path.GetFileName(Environment.ProcessPath ?? "");
        return name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase)
            || name.Equals("app-version.txt", StringComparison.OrdinalIgnoreCase)
            || name.Equals("InsuranceRefill.Updater.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals(runningUpdater, StringComparison.OrdinalIgnoreCase)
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

    private static bool IsSha256(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length == 64 && value.All(Uri.IsHexDigit);

    private sealed class PatchManifest
    {
        public string Track { get; set; } = "";
        public string ProductId { get; set; } = "";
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
