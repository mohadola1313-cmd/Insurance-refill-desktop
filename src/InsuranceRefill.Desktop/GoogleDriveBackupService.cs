using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using InsuranceRefill.Core;
using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Desktop;

public sealed record BranchDriveAccount(string Branch,string Email,string FolderId);
public sealed record BranchDriveBackupState(string Branch,string Email,string FolderId,string LastSuccessfulBackupUtc,string LastSha256,string LastDriveFileId);

/// <summary>
/// Required branch database backup to the branch's own Google Drive account.
/// A new cloud object is staged and verified before the previous object is removed.
/// </summary>
public sealed class GoogleDriveBackupService(Database database, BranchCloudSnapshotService branchSnapshots)
{
    private const string AppFolderName = "Insurance Refill Desktop Backups";
    private const string BackupMimeType = "application/gzip";
    private const long MaxDatabaseBytes = 250L * 1024 * 1024;
    private static readonly string CredentialsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InsuranceRefill-GoogleDrive", "google-oauth-client.json");

    public static string OAuthClientPath => CredentialsPath;

    private readonly Database _database = database;
    private readonly BranchCloudSnapshotService _branchSnapshots = branchSnapshots;

    public async Task<BranchDriveAccount> VerifyAndRegisterBranchAccountAsync(
        string branch, string email, CancellationToken ct = default)
    {
        branch = NormalizeBranch(branch);
        email = NormalizeEmail(email);
        var existing = await GetStateAsync(branch, ct);
        if (existing is not null && !string.Equals(existing.Email, email, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Changing the registered Google Drive email requires Admin approval. This branch's existing Drive account was not changed.");
        var drive = await ConnectAsync(branch, email, ct);
        var actualEmail = await GetAuthenticatedEmailAsync(drive, ct);
        if (!string.Equals(actualEmail, email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Google authenticated as '{actualEmail ?? "unknown"}', not '{email}'. Sign in with the branch's registered Google account.");

        var folderId = await EnsureBranchFolderAsync(drive, branch, ct);
        var account = new BranchDriveAccount(branch, actualEmail!, folderId);
        await SaveAccountAsync(account, ct);
        return account;
    }

    public async Task<BranchDriveBackupState> ChangeRegisteredAccountAsync(
        string branch, string newEmail, GoogleDriveCentralReferenceSyncService central, CancellationToken ct = default)
    {
        branch = NormalizeBranch(branch);
        newEmail = NormalizeEmail(newEmail);
        var previous = await GetStateAsync(branch, ct)
            ?? throw new InvalidOperationException("This branch has no existing Google Drive account to change.");

        if (string.Equals(previous.Email, newEmail, StringComparison.OrdinalIgnoreCase))
            return await BackupNowAsync(branch, ct);

        var newDrive = await ConnectAsync(branch, newEmail, ct);
        var actualEmail = await GetAuthenticatedEmailAsync(newDrive, ct);
        if (!string.Equals(actualEmail, newEmail, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Google authenticated with a different account than the new branch email.");

        // Admin must approve and share the new email before the local account is switched.
        await central.ValidateBranchAccessAsync(branch, newEmail, ct);
        var newFolderId = await EnsureBranchFolderAsync(newDrive, branch, ct);
        await SaveAccountAsync(new BranchDriveAccount(branch, newEmail, newFolderId), ct);
        try
        {
            // Uploads the current local database to the new Drive, reads it back,
            // verifies SHA-256, then commits the new account and backup timestamp.
            return await BackupNowAsync(branch, ct);
        }
        catch
        {
            await SaveAccountAsync(new BranchDriveAccount(previous.Branch, previous.Email, previous.FolderId), CancellationToken.None);
            throw;
        }
    }

    public async Task<BranchDriveBackupState?> GetStateAsync(string branch, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Branch,GoogleEmail,DriveFolderId,LastSuccessfulBackupUtc,LastSha256,LastDriveFileId
            FROM BranchDriveBackupState WHERE Branch=$branch COLLATE NOCASE LIMIT 1;
            """;
        command.Parameters.AddWithValue("$branch", NormalizeBranch(branch));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new BranchDriveBackupState(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5));
    }

    public async Task<bool> IsBackupDueAsync(string branch, CancellationToken ct = default)
    {
        var state = await GetStateAsync(branch, ct);
        if (state is null || !DateTimeOffset.TryParse(state.LastSuccessfulBackupUtc, out var last))
            return true;
        return DateTimeOffset.UtcNow - last >= TimeSpan.FromHours(24);
    }

    public async Task<BranchDriveBackupState> BackupNowAsync(string branch, CancellationToken ct = default)
    {
        branch = NormalizeBranch(branch);
        var state = await GetStateAsync(branch, ct)
            ?? throw new InvalidOperationException("This branch has no verified Google Drive account. Complete branch Drive registration first.");

        var drive = await ConnectAsync(branch, state.Email, ct);
        var actualEmail = await GetAuthenticatedEmailAsync(drive, ct);
        if (!string.Equals(actualEmail, state.Email, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The connected Google account does not match this branch's registered Drive email.");

        var folderId = await EnsureBranchFolderAsync(drive, branch, ct);
        if (!string.Equals(folderId, state.FolderId, StringComparison.Ordinal))
        {
            await SaveAccountAsync(new BranchDriveAccount(branch, state.Email, folderId), ct);
            state = (await GetStateAsync(branch, ct))!;
        }

        var backupRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InsuranceRefill-GoogleDrive", "Backups");
        Directory.CreateDirectory(backupRoot);
        var safeBranch = SafeFilePart(branch);
        var stagingLocal = Path.Combine(backupRoot, $".{safeBranch}-{Guid.NewGuid():N}.staging.db");
        var finalLocal = Path.Combine(backupRoot, $"{safeBranch}-latest.db.gz");
        string? stagedDriveId = null;
        var cloudObjectPromoted = false;

        try
        {
            var package = await _branchSnapshots.CreateLocalBackupPackageAsync(branch, ct);
            if (package.Data.Length <= 0 || package.Data.LongLength > MaxDatabaseBytes)
                throw new InvalidOperationException("The branch backup is empty or exceeds the 250 MB safety limit.");
            await File.WriteAllBytesAsync(stagingLocal, package.Data, ct);
            await ValidateCompressedBranchDatabaseAsync(stagingLocal, ct);
            var hash = package.Sha256;
            var metadata = new Google.Apis.Drive.v3.Data.File
            {
                Name = $".{safeBranch}-{Guid.NewGuid():N}.staging.db",
                MimeType = BackupMimeType,
                Parents = [folderId],
                AppProperties = new Dictionary<string, string>
                {
                    ["application"] = "InsuranceRefillDesktop",
                    ["backupType"] = "branch-database",
                    ["branch"] = branch,
                    ["sha256"] = hash,
                    ["createdAtUtc"] = DateTimeOffset.UtcNow.ToString("O")
                }
            };

            await using (var input = new FileStream(stagingLocal, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var upload = drive.Files.Create(metadata, input, BackupMimeType);
                upload.Fields = "id,name,size,parents,appProperties";
                await upload.UploadAsync(ct);
                stagedDriveId = upload.ResponseBody?.Id
                    ?? throw new InvalidOperationException("Google Drive did not return the uploaded backup file ID.");
            }

            var cloudHash = await DownloadAndHashAsync(drive, stagedDriveId, ct);
            if (!string.Equals(hash, cloudHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Google Drive backup verification failed: the uploaded file hash does not match the local database.");

            // Both new copies are now prepared and the cloud copy has been read back and verified.
            File.Move(stagingLocal, finalLocal, true);

            var finalName = $"{safeBranch}-latest.db";
            var rename = new Google.Apis.Drive.v3.Data.File { Name = finalName };
            var renameRequest = drive.Files.Update(rename, stagedDriveId);
            renameRequest.Fields = "id,name";
            await renameRequest.ExecuteAsync(ct);
            cloudObjectPromoted = true;

            var completedAt = DateTimeOffset.UtcNow.ToString("O");
            await SaveSuccessfulBackupAsync(branch, state.Email, folderId, completedAt, hash, stagedDriveId, ct);

            // Cleanup is deliberately after the new cloud and local copies are committed.
            // A cleanup failure must never delete the newly promoted backup.
            try
            {
                var oldFiles = await FindPreviousBackupsAsync(drive, folderId, branch, ct);
                foreach (var old in oldFiles.Where(x => x.Id != stagedDriveId))
                {
                    try { await drive.Files.Delete(old.Id).ExecuteAsync(ct); } catch { }
                }
            }
            catch { /* Cleanup failure must not invalidate the verified backup. */ }

            return (await GetStateAsync(branch, ct))!;
        }
        catch
        {
            // A failed attempt never updates the successful-backup timestamp.
            // Keep the previous verified cloud copy and previous state available for retry.
            if (!cloudObjectPromoted && !string.IsNullOrWhiteSpace(stagedDriveId))
            {
                try { await drive.Files.Delete(stagedDriveId).ExecuteAsync(CancellationToken.None); } catch { }
            }
            throw;
        }
        finally
        {
            try { if (File.Exists(stagingLocal)) File.Delete(stagingLocal); } catch { }
        }
    }

    private static async Task<string?> GetAuthenticatedEmailAsync(DriveService drive, CancellationToken ct)
    {
        var request = drive.About.Get();
        request.Fields = "user(emailAddress)";
        var about = await request.ExecuteAsync(ct);
        return about.User?.EmailAddress?.Trim();
    }

    private async Task<DriveService> ConnectAsync(string branch, string email, CancellationToken ct)
    {
        if (!File.Exists(CredentialsPath))
            throw new FileNotFoundException(
                "Google OAuth Desktop client configuration is missing. Configure google-oauth-client.json before registering branch Drive accounts.",
                CredentialsPath);

        await using var stream = new FileStream(CredentialsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var secrets = GoogleClientSecrets.FromStream(stream);
        var tokenKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(branch + "|" + email))).ToLowerInvariant();
        var tokenPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InsuranceRefill-GoogleDrive", "GoogleDriveBackupTokens", tokenKey);
        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            secrets.Secrets, [DriveService.Scope.Drive], "branch-backup-" + tokenKey,
            ct, new FileDataStore(tokenPath, true));
        return new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "Insurance Refill Desktop Google Drive Backup"
        });
    }

    private static async Task<string> EnsureBranchFolderAsync(DriveService drive, string branch, CancellationToken ct)
    {
        var rootId = await FindOrCreateFolderAsync(drive, AppFolderName, "root", ct);
        return await FindOrCreateFolderAsync(drive, branch, rootId, ct);
    }

    private static async Task<string> FindOrCreateFolderAsync(DriveService drive, string name, string parentId, CancellationToken ct)
    {
        var escaped = name.Replace("'", "\\'");
        var list = drive.Files.List();
        list.Q = $"name='{escaped}' and mimeType='application/vnd.google-apps.folder' and '{parentId}' in parents and trashed=false";
        list.PageSize = 100;
        list.Fields = "files(id,name,mimeType,parents)";
        var result = await list.ExecuteAsync(ct);
        var existing = result.Files?.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(existing?.Id)) return existing.Id;

        var folder = new Google.Apis.Drive.v3.Data.File
        {
            Name = name,
            MimeType = "application/vnd.google-apps.folder",
            Parents = parentId == "root" ? null : [parentId]
        };
        var createRequest = drive.Files.Create(folder);
        createRequest.Fields = "id,name,mimeType";
        var created = await createRequest.ExecuteAsync(ct);
        return created.Id ?? throw new InvalidOperationException($"Google Drive did not create the folder '{name}'.");
    }

    private static async Task<string> DownloadAndHashAsync(DriveService drive, string fileId, CancellationToken ct)
    {
        await using var memory = new MemoryStream();
        await drive.Files.Get(fileId).DownloadAsync(memory, ct);
        return Convert.ToHexString(SHA256.HashData(memory.ToArray())).ToLowerInvariant();
    }

    private static async Task<List<Google.Apis.Drive.v3.Data.File>> FindPreviousBackupsAsync(
        DriveService drive, string folderId, string branch, CancellationToken ct)
    {
        var list = drive.Files.List();
        list.Q = $"'{folderId}' in parents and trashed=false";
        list.PageSize = 1000;
        list.Fields = "files(id,name,appProperties,parents),nextPageToken";
        var result = await list.ExecuteAsync(ct);
        return (result.Files ?? []).Where(file =>
            file.AppProperties is not null &&
            file.AppProperties.TryGetValue("application", out var app) && app == "InsuranceRefillDesktop" &&
            file.AppProperties.TryGetValue("backupType", out var type) && type == "branch-database" &&
            file.AppProperties.TryGetValue("branch", out var value) &&
            string.Equals(value, branch, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async Task SaveAccountAsync(BranchDriveAccount account, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO BranchDriveBackupState(Branch,GoogleEmail,DriveFolderId,LastSuccessfulBackupUtc,LastSha256,LastDriveFileId,UpdatedAt)
            VALUES($branch,$email,$folder,'','','',$at)
            ON CONFLICT(Branch) DO UPDATE SET
              GoogleEmail=excluded.GoogleEmail,
              DriveFolderId=excluded.DriveFolderId,
              UpdatedAt=excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$branch", account.Branch);
        command.Parameters.AddWithValue("$email", account.Email);
        command.Parameters.AddWithValue("$folder", account.FolderId);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task SaveSuccessfulBackupAsync(
        string branch, string email, string folderId, string completedAt, string hash, string fileId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BranchDriveBackupState
            SET GoogleEmail=$email,DriveFolderId=$folder,LastSuccessfulBackupUtc=$at,
                LastSha256=$hash,LastDriveFileId=$file,UpdatedAt=$at
            WHERE Branch=$branch COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$branch", branch);
        command.Parameters.AddWithValue("$email", email);
        command.Parameters.AddWithValue("$folder", folderId);
        command.Parameters.AddWithValue("$at", completedAt);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$file", fileId);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("The branch backup state could not be committed locally.");
    }

    private static async Task ValidateCompressedBranchDatabaseAsync(string packagePath, CancellationToken ct)
    {
        var tempDb = Path.Combine(Path.GetTempPath(), "InsuranceRefill-GoogleDrive", "DriveBackupValidation", Guid.NewGuid().ToString("N") + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(tempDb)!);
        try
        {
            await using (var input = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            await using (var output = new FileStream(tempDb, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await gzip.CopyToAsync(output, ct);

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempDb,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            await connection.OpenAsync(ct);
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check;";
            var result = Convert.ToString(await command.ExecuteScalarAsync(ct));
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The generated branch SQLite backup did not pass integrity_check.");
        }
        finally
        {
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static string NormalizeBranch(string value)
    {
        var branch = (value ?? "").Trim();
        if (branch.Length is < 2 or > 50 || branch.Any(char.IsControl))
            throw new ArgumentException("A valid branch name is required.", nameof(value));
        return branch;
    }

    private static string NormalizeEmail(string value)
    {
        var email = (value ?? "").Trim();
        try { _ = new System.Net.Mail.MailAddress(email); }
        catch { throw new ArgumentException("Enter a valid branch Google email address.", nameof(value)); }
        return email;
    }

    private static string SafeFilePart(string value)
    {
        var result = string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        return result.Length > 60 ? result[..60] : result;
    }
}
