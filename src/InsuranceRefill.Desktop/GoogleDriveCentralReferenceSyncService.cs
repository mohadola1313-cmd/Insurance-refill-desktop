using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using InsuranceRefill.Core;
using Microsoft.Data.Sqlite;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace InsuranceRefill.Desktop;

public sealed record CentralBranchRegistryEntry(string Branch, string GoogleEmail, string Approval, string UpdatedAt, string UpdatedBy, string DriveFolderId = "");

/// <summary>
/// Publishes immutable, hash-verified Master/Milk releases in the Admin-owned Drive folder.
/// Branch accounts can only read releases; they must be shared on the folder as Viewer.
/// </summary>
public sealed class GoogleDriveCentralReferenceSyncService
{
    public const string AdminEmail = "mohadola131313@gmail.com";
    public const string CentralFolderName = "Insurance Refill Portal Central";
    private const string PointerFileName = "current-reference.json";
    private const string JsonMimeType = "application/json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string _credentialsPath;
    private readonly string _tokenRoot;

    public GoogleDriveCentralReferenceSyncService(string? credentialsPath = null, string? tokenRoot = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _credentialsPath = credentialsPath ?? GoogleDriveBackupService.OAuthClientPath;
        _tokenRoot = tokenRoot ?? Path.Combine(local, "InsuranceRefill-GoogleDrive", "CentralDriveTokens");
    }

    public async Task<string> PublishAsync(
        IEnumerable<MasterCode> master,
        IEnumerable<MasterCode> milk,
        string publishedBy,
        CancellationToken ct = default)
    {
        var masterRows = Normalize(master);
        var milkRows = Normalize(milk);
        if (masterRows.Count == 0) throw new InvalidOperationException("Cannot publish an empty Master reference.");
        if (milkRows.Count == 0) throw new InvalidOperationException("Cannot publish an empty Milk reference.");

        var drive = await ConnectAsync(AdminEmail, isAdmin: true, ct);
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        EnsureAdmin(actualEmail);
        var folderId = await EnsureAdminFolderAsync(drive, actualEmail, ct);

        var version = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        var publishedAt = DateTimeOffset.UtcNow.ToString("O");
        var release = new ReleaseDocument(version, publishedAt, publishedBy, masterRows.Count, milkRows.Count, masterRows, milkRows);
        var releaseBytes = JsonSerializer.SerializeToUtf8Bytes(release, JsonOptions);
        var hash = Sha256(releaseBytes);

        var releaseFile = new DriveFile
        {
            Name = $"reference-{version}.json",
            MimeType = JsonMimeType,
            Parents = [folderId],
            AppProperties = new Dictionary<string, string>
            {
                ["application"] = "InsuranceRefillDesktop",
                ["contentType"] = "central-reference-release",
                ["version"] = version,
                ["sha256"] = hash
            }
        };
        var releaseId = await CreateJsonFileAsync(drive, releaseFile, releaseBytes, ct);
        var downloaded = await DownloadBytesAsync(drive, releaseId, ct);
        if (!string.Equals(hash, Sha256(downloaded), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The uploaded central reference failed SHA-256 read-back verification. The current release pointer was not changed.");

        var pointer = new PointerDocument(version, publishedAt, releaseId, hash, masterRows.Count, milkRows.Count);
        var pointerBytes = JsonSerializer.SerializeToUtf8Bytes(pointer, JsonOptions);
        await CreateOrReplaceJsonFileAsync(drive, folderId, PointerFileName, pointerBytes, ct);
        return version;
    }

    public async Task<CentralReferenceSnapshot?> DownloadCurrentAsync(string branchEmail, CancellationToken ct = default)
    {
        branchEmail = NormalizeEmail(branchEmail);
        var drive = await ConnectAsync(branchEmail, isAdmin: false, ct);
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        if (!string.Equals(actualEmail, branchEmail, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"Google authenticated as '{actualEmail}', not the registered branch email '{branchEmail}'.");

        var folder = await FindAdminFolderAsync(drive, ct);
        await EnsureViewerPermissionAsync(drive, folder.Id!, actualEmail, ct);
        var pointerFile = await FindFileAsync(drive, folder.Id!, PointerFileName, ct);
        if (pointerFile is null) return null;

        var pointerBytes = await DownloadBytesAsync(drive, pointerFile.Id!, ct);
        var pointer = JsonSerializer.Deserialize<PointerDocument>(pointerBytes, JsonOptions)
            ?? throw new InvalidDataException("The central reference pointer is empty or invalid.");
        if (string.IsNullOrWhiteSpace(pointer.Version) || string.IsNullOrWhiteSpace(pointer.ReleaseFileId) ||
            string.IsNullOrWhiteSpace(pointer.Sha256) || pointer.MasterCount <= 0 || pointer.MilkCount <= 0)
            throw new InvalidDataException("The central reference pointer is incomplete.");

        var releaseBytes = await DownloadBytesAsync(drive, pointer.ReleaseFileId, ct);
        if (!string.Equals(pointer.Sha256, Sha256(releaseBytes), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Central reference SHA-256 verification failed. Existing local reference tables were not changed.");

        var release = JsonSerializer.Deserialize<ReleaseDocument>(releaseBytes, JsonOptions)
            ?? throw new InvalidDataException("The central reference release is empty or invalid.");
        if (!string.Equals(release.Version, pointer.Version, StringComparison.Ordinal) ||
            release.MasterCount != pointer.MasterCount || release.MilkCount != pointer.MilkCount)
            throw new InvalidDataException("Central reference metadata does not match the published pointer.");

        var master = Normalize(release.Master ?? []);
        var milk = Normalize(release.Milk ?? []);
        if (master.Count != pointer.MasterCount || milk.Count != pointer.MilkCount)
            throw new InvalidDataException("Central reference row counts failed validation. Existing local reference tables were not changed.");

        return new CentralReferenceSnapshot(pointer.Version, release.PublishedAt, master, milk);
    }

    public async Task<IReadOnlyList<CentralBranchRegistryEntry>> GetBranchRegistryAsync(CancellationToken ct = default)
    {
        var drive = await ConnectAsync(AdminEmail, isAdmin: true, ct);
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        EnsureAdmin(actualEmail);
        var folderId = await EnsureAdminFolderAsync(drive, actualEmail, ct);
        var document = await ReadRegistryAsync(drive, folderId, ct);
        return document.Branches.OrderBy(x => x.Branch, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task UpsertBranchAsync(
        string branch, string googleEmail, string approval, string updatedBy, CancellationToken ct = default)
    {
        branch = NormalizeBranch(branch);
        googleEmail = NormalizeEmail(googleEmail);
        approval = (approval ?? "").Trim().ToLowerInvariant();
        if (approval is not ("pending" or "approved" or "rejected"))
            throw new ArgumentException("Approval must be pending, approved, or rejected.", nameof(approval));

        var drive = await ConnectAsync(AdminEmail, isAdmin: true, ct);
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        EnsureAdmin(actualEmail);
        var folderId = await EnsureAdminFolderAsync(drive, actualEmail, ct);
        var document = await ReadRegistryAsync(drive, folderId, ct);
        var old = document.Branches.FirstOrDefault(x => string.Equals(x.Branch, branch, StringComparison.OrdinalIgnoreCase));
        var branchFolderId = old?.DriveFolderId;
        if (string.IsNullOrWhiteSpace(branchFolderId))
            branchFolderId = await EnsureBranchFolderAsync(drive, folderId, branch, ct);

        // Approved branches get Viewer access to shared reference data and Writer
        // access only to their own Admin-owned snapshot folder.
        if (approval == "approved")
        {
            await GrantPermissionAsync(drive, folderId, googleEmail, "reader", ct);
            await GrantPermissionAsync(drive, branchFolderId, googleEmail, "writer", ct);
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var next = document.Branches
            .Where(x => !string.Equals(x.Branch, branch, StringComparison.OrdinalIgnoreCase))
            .Append(new CentralBranchRegistryEntry(branch, googleEmail, approval, now, updatedBy, branchFolderId))
            .OrderBy(x => x.Branch, StringComparer.OrdinalIgnoreCase)
            .ToList();
        await WriteRegistryAsync(drive, folderId, new RegistryDocument(1, now, updatedBy, next), ct);

        // Revoke old or non-approved access only after the authoritative registry is committed.
        if (old is not null && !string.Equals(old.GoogleEmail, googleEmail, StringComparison.OrdinalIgnoreCase))
        {
            await RevokePermissionAsync(drive, folderId, old.GoogleEmail, ct);
            if (!string.IsNullOrWhiteSpace(old.DriveFolderId))
                await RevokePermissionAsync(drive, old.DriveFolderId, old.GoogleEmail, ct);
        }
        if (approval != "approved")
        {
            await RevokePermissionAsync(drive, folderId, googleEmail, ct);
            await RevokePermissionAsync(drive, branchFolderId, googleEmail, ct);
        }
    }

    public async Task ValidateBranchAccessAsync(string branch, string googleEmail, CancellationToken ct = default)
    {
        _ = await GetApprovedBranchEntryAsync(branch, googleEmail, ct);
    }

    public async Task<string> GetApprovedBranchFolderIdAsync(string branch, string googleEmail, CancellationToken ct = default)
    {
        var entry = await GetApprovedBranchEntryAsync(branch, googleEmail, ct);
        return entry.DriveFolderId;
    }

    public async Task<string> GetAdminBranchFolderIdAsync(string branch, CancellationToken ct = default)
    {
        branch = NormalizeBranch(branch);
        var drive = await ConnectAsync(AdminEmail, isAdmin: true, ct);
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        EnsureAdmin(actualEmail);
        var rootId = await EnsureAdminFolderAsync(drive, actualEmail, ct);
        var registry = await ReadRegistryAsync(drive, rootId, ct);
        var entry = registry.Branches.FirstOrDefault(x => string.Equals(x.Branch, branch, StringComparison.OrdinalIgnoreCase));
        if (entry is null || !string.Equals(entry.Approval, "approved", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(entry.DriveFolderId))
            throw new UnauthorizedAccessException($"Branch '{branch}' is not approved or has no central Drive folder.");
        return entry.DriveFolderId;
    }

    internal Task<DriveService> ConnectBranchWriteAsync(string email, CancellationToken ct = default) =>
        ConnectAsync(NormalizeEmail(email), isAdmin: false, ct, writeAccess: true);

    internal async Task<DriveService> ConnectAdminDriveAsync(CancellationToken ct = default)
    {
        var drive = await ConnectAsync(AdminEmail, isAdmin: true, ct);
        EnsureAdmin(await GetSignedInEmailAsync(drive, ct));
        return drive;
    }

    private async Task<CentralBranchRegistryEntry> GetApprovedBranchEntryAsync(string branch, string googleEmail, CancellationToken ct)
    {
        branch = NormalizeBranch(branch);
        googleEmail = NormalizeEmail(googleEmail);
        var drive = await ConnectAsync(googleEmail, isAdmin: false, ct);
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        if (!string.Equals(actualEmail, googleEmail, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The authenticated Google account does not match this branch's registered email.");

        var folder = await FindAdminFolderAsync(drive, ct);
        await EnsureViewerPermissionAsync(drive, folder.Id!, actualEmail, ct);
        var registryFile = await FindFileAsync(drive, folder.Id!, "branch-registry.json", ct)
            ?? throw new UnauthorizedAccessException("The central branch registry has not been published. Ask Admin to register this branch.");
        var bytes = await DownloadBytesAsync(drive, registryFile.Id!, ct);
        var registry = JsonSerializer.Deserialize<RegistryDocument>(bytes, JsonOptions)
            ?? throw new InvalidDataException("The central branch registry is invalid.");
        var entry = registry.Branches.FirstOrDefault(x => string.Equals(x.Branch, branch, StringComparison.OrdinalIgnoreCase));
        if (entry is null ||
            !string.Equals(entry.Approval, "approved", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(entry.GoogleEmail, actualEmail, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(entry.DriveFolderId))
            throw new UnauthorizedAccessException("This branch is not approved in the central Admin registry, or its registered Google email does not match.");
        await EnsureWriterPermissionAsync(drive, entry.DriveFolderId, actualEmail, ct);
        return entry;
    }

    private static async Task<RegistryDocument> ReadRegistryAsync(DriveService drive, string folderId, CancellationToken ct)
    {
        var file = await FindFileAsync(drive, folderId, "branch-registry.json", ct);
        if (file is null)
            return new RegistryDocument(1, DateTimeOffset.UtcNow.ToString("O"), AdminEmail, []);
        var bytes = await DownloadBytesAsync(drive, file.Id!, ct);
        var document = JsonSerializer.Deserialize<RegistryDocument>(bytes, JsonOptions)
            ?? throw new InvalidDataException("The central branch registry file is invalid.");
        if (document.SchemaVersion != 1 || document.Branches is null)
            throw new InvalidDataException("The central branch registry schema is unsupported.");
        return document;
    }

    private static Task WriteRegistryAsync(DriveService drive, string folderId, RegistryDocument document, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        return CreateOrReplaceJsonFileAsync(drive, folderId, "branch-registry.json", bytes, ct);
    }

    private static async Task GrantPermissionAsync(DriveService drive, string folderId, string email, string role, CancellationToken ct)
    {
        var request = drive.Permissions.List(folderId);
        request.Fields = "permissions(id,type,emailAddress,role)";
        var result = await request.ExecuteAsync(ct);
        var existing = result.Permissions?.FirstOrDefault(x =>
            string.Equals(x.EmailAddress, email, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (string.Equals(existing.Role, role, StringComparison.OrdinalIgnoreCase)) return;
            var update = drive.Permissions.Update(new Google.Apis.Drive.v3.Data.Permission { Role = role }, folderId, existing.Id);
            update.Fields = "id,type,emailAddress,role";
            await update.ExecuteAsync(ct);
            return;
        }

        var create = drive.Permissions.Create(new Google.Apis.Drive.v3.Data.Permission
        {
            Type = "user",
            Role = role,
            EmailAddress = email
        }, folderId);
        create.Fields = "id,type,emailAddress,role";
        await create.ExecuteAsync(ct);
    }

    private static async Task RevokePermissionAsync(DriveService drive, string folderId, string email, CancellationToken ct)
    {
        var request = drive.Permissions.List(folderId);
        request.Fields = "permissions(id,type,emailAddress,role)";
        var result = await request.ExecuteAsync(ct);
        var existing = result.Permissions?.FirstOrDefault(x =>
            string.Equals(x.EmailAddress, email, StringComparison.OrdinalIgnoreCase));
        if (existing?.Id is not null)
            await drive.Permissions.Delete(folderId, existing.Id).ExecuteAsync(ct);
    }

    private static async Task EnsureWriterPermissionAsync(DriveService drive, string folderId, string email, CancellationToken ct)
    {
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        if (!string.Equals(actualEmail, email, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The authenticated Google account does not match the registered branch email.");

        // capabilities.canEdit reports the effective permission without requiring
        // the branch user to enumerate the folder's permission list.
        var request = drive.Files.Get(folderId);
        request.Fields = "id,mimeType,owners(emailAddress),capabilities(canEdit)";
        var folder = await request.ExecuteAsync(ct);
        EnsureFolderOwner(folder, AdminEmail);
        if (!string.Equals(folder.MimeType, "application/vnd.google-apps.folder", StringComparison.OrdinalIgnoreCase) ||
            folder.Capabilities?.CanEdit != true)
            throw new UnauthorizedAccessException("The branch does not have Writer access to its dedicated snapshot folder.");
    }

    private static async Task<string> EnsureBranchFolderAsync(DriveService drive, string rootId, string branch, CancellationToken ct)
    {
        var safe = string.Concat(branch.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        var name = "branch-" + (safe.Length > 60 ? safe[..60] : safe);
        var escaped = name.Replace("\\", "\\\\").Replace("'", "\\'");
        var list = drive.Files.List();
        list.Q = $"name='{escaped}' and mimeType='application/vnd.google-apps.folder' and '{rootId}' in parents and trashed=false";
        list.PageSize = 100;
        list.Fields = "files(id,name,mimeType,owners(emailAddress))";
        var result = await list.ExecuteAsync(ct);
        var existing = (result.Files ?? []).FirstOrDefault();
        if (existing?.Id is not null)
        {
            EnsureFolderOwner(existing, AdminEmail);
            return existing.Id;
        }
        var create = drive.Files.Create(new DriveFile
        {
            Name = name,
            MimeType = "application/vnd.google-apps.folder",
            Parents = [rootId]
        });
        create.Fields = "id,name,mimeType,parents";
        var created = await create.ExecuteAsync(ct);
        return created.Id ?? throw new InvalidOperationException("Google Drive did not create the branch snapshot folder.");
    }

    private static string NormalizeBranch(string branch)
    {
        branch = (branch ?? "").Trim();
        if (branch.Length is < 2 or > 50 || branch.Any(ch => char.IsControl(ch) || ch is '/' or '\\'))
            throw new ArgumentException("A valid branch name is required.", nameof(branch));
        return branch;
    }

    public static async Task<string> GetLocalVersionAsync(Database database, CancellationToken ct = default)
    {
        await using var c = await database.OpenAsync(ct);
        var q = c.CreateCommand();
        q.CommandText = "SELECT Version FROM CentralReferenceState WHERE Id=1;";
        return Convert.ToString(await q.ExecuteScalarAsync(ct)) ?? "";
    }

    public static async Task SaveLocalVersionAsync(Database database, string version, string publishedAt, CancellationToken ct = default)
    {
        await using var c = await database.OpenAsync(ct);
        var q = c.CreateCommand();
        q.CommandText = "UPDATE CentralReferenceState SET Version=$version,PublishedAt=$publishedAt WHERE Id=1;";
        q.Parameters.AddWithValue("$version", version);
        q.Parameters.AddWithValue("$publishedAt", publishedAt);
        await q.ExecuteNonQueryAsync(ct);
    }

    public async Task ApplyToLocalAsync(Database database, CentralReferenceSnapshot snapshot, CancellationToken ct = default)
    {
        var master = Normalize(snapshot.Master);
        var milk = Normalize(snapshot.Milk);
        if (master.Count == 0 || milk.Count == 0)
            throw new InvalidDataException("The downloaded Master or Milk reference is empty.");

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = await database.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            var clear = connection.CreateCommand();
            clear.Transaction = (SqliteTransaction)transaction;
            clear.CommandText = "DELETE FROM MasterCodes; DELETE FROM MilkCodes;";
            await clear.ExecuteNonQueryAsync(ct);

            foreach (var item in master)
                await InsertReferenceAsync(connection, (SqliteTransaction)transaction, "MasterCodes", item, now, ct);
            foreach (var item in milk)
                await InsertReferenceAsync(connection, (SqliteTransaction)transaction, "MilkCodes", item, now, ct);

            var masterLog = connection.CreateCommand();
            masterLog.Transaction = (SqliteTransaction)transaction;
            masterLog.CommandText = "INSERT INTO MasterRefreshRuns(RefreshedAt,SourceFile,AddedCount,RemovedCount,TotalCodes) VALUES($at,$source,0,0,$count);";
            masterLog.Parameters.AddWithValue("$at", now);
            masterLog.Parameters.AddWithValue("$source", "Google Drive central release " + snapshot.Version);
            masterLog.Parameters.AddWithValue("$count", master.Count);
            await masterLog.ExecuteNonQueryAsync(ct);

            var milkLog = connection.CreateCommand();
            milkLog.Transaction = (SqliteTransaction)transaction;
            milkLog.CommandText = "INSERT INTO MilkRefreshRuns(RefreshedAt,SourceFile,TotalCodes) VALUES($at,$source,$count);";
            milkLog.Parameters.AddWithValue("$at", now);
            milkLog.Parameters.AddWithValue("$source", "Google Drive central release " + snapshot.Version);
            milkLog.Parameters.AddWithValue("$count", milk.Count);
            await milkLog.ExecuteNonQueryAsync(ct);

            var state = connection.CreateCommand();
            state.Transaction = (SqliteTransaction)transaction;
            state.CommandText = "UPDATE CentralReferenceState SET Version=$version,PublishedAt=$publishedAt WHERE Id=1;";
            state.Parameters.AddWithValue("$version", snapshot.Version);
            state.Parameters.AddWithValue("$publishedAt", snapshot.PublishedAt);
            await state.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    private async Task<DriveService> ConnectAsync(string email, bool isAdmin, CancellationToken ct, bool writeAccess = false)
    {
        if (!System.IO.File.Exists(_credentialsPath))
            throw new FileNotFoundException("Google OAuth Desktop client configuration is missing.", _credentialsPath);
        Directory.CreateDirectory(_tokenRoot);
        await using var stream = new FileStream(_credentialsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var secrets = GoogleClientSecrets.FromStream(stream);
        var scope = isAdmin || writeAccess ? DriveService.Scope.Drive : DriveService.Scope.DriveReadonly;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.ToLowerInvariant() + "|" + scope))).ToLowerInvariant();
        var tokenPath = Path.Combine(_tokenRoot, key);
        var credential = await GoogleOAuthAuthorization.AuthorizeAsync(
            secrets.Secrets, [scope], "central-reference-" + key, new FileDataStore(tokenPath, true), ct);
        return new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "Insurance Refill Desktop Central References"
        });
    }

    private static async Task<string> GetSignedInEmailAsync(DriveService drive, CancellationToken ct)
    {
        var request = drive.About.Get();
        request.Fields = "user(emailAddress)";
        var about = await request.ExecuteAsync(ct);
        return about.User?.EmailAddress?.Trim()
            ?? throw new UnauthorizedAccessException("Google Drive did not return the authenticated account email.");
    }

    private static void EnsureAdmin(string email)
    {
        if (!string.Equals(email, AdminEmail, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"Only the central Admin Google account ({AdminEmail}) can publish Master and Milk.");
    }

    private static async Task<string> EnsureAdminFolderAsync(DriveService drive, string ownerEmail, CancellationToken ct)
    {
        var folder = await FindFolderByNameAsync(drive, ct);
        if (folder is not null)
        {
            EnsureFolderOwner(folder, ownerEmail);
            return folder.Id!;
        }

        var create = drive.Files.Create(new DriveFile
        {
            Name = CentralFolderName,
            MimeType = "application/vnd.google-apps.folder"
        });
        create.Fields = "id,name,mimeType,owners(emailAddress)";
        var created = await create.ExecuteAsync(ct);
        if (string.IsNullOrWhiteSpace(created.Id))
            throw new InvalidOperationException("Google Drive did not return the central folder ID.");
        return created.Id;
    }

    private static async Task<DriveFile> FindAdminFolderAsync(DriveService drive, CancellationToken ct)
    {
        var folder = await FindFolderByNameAsync(drive, ct)
            ?? throw new DirectoryNotFoundException($"The Admin-owned folder '{CentralFolderName}' was not found. Ask Admin to create it and share it with this branch as Viewer.");
        var aboutRequest = drive.About.Get();
        aboutRequest.Fields = "user(emailAddress)";
        var about = await aboutRequest.ExecuteAsync(ct);
        var email = about.User?.EmailAddress?.Trim() ?? "";
        EnsureFolderOwner(folder, AdminEmail);
        if (string.Equals(email, AdminEmail, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The central reference reader is connected as the Admin account; use a branch Google account to validate Viewer access.");
        return folder;
    }

    private static async Task<DriveFile?> FindFolderByNameAsync(DriveService drive, CancellationToken ct)
    {
        var list = drive.Files.List();
        var escaped = CentralFolderName.Replace("\\", "\\\\").Replace("'", "\\'");
        list.Q = $"name='{escaped}' and mimeType='application/vnd.google-apps.folder' and trashed=false";
        list.PageSize = 100;
        list.Fields = "files(id,name,mimeType,owners(emailAddress))";
        list.Spaces = "drive";
        var result = await list.ExecuteAsync(ct);
        return (result.Files ?? []).FirstOrDefault(x => x.Owners?.Any(o =>
            string.Equals(o.EmailAddress, AdminEmail, StringComparison.OrdinalIgnoreCase)) == true);
    }

    private static void EnsureFolderOwner(DriveFile folder, string expectedOwner)
    {
        if (folder.Owners?.Any(o => string.Equals(o.EmailAddress, expectedOwner, StringComparison.OrdinalIgnoreCase)) != true)
            throw new UnauthorizedAccessException($"The central folder is not owned by the configured Admin account ({expectedOwner}).");
    }

    private static async Task EnsureViewerPermissionAsync(DriveService drive, string folderId, string email, CancellationToken ct)
    {
        var actualEmail = await GetSignedInEmailAsync(drive, ct);
        if (!string.Equals(actualEmail, email, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The authenticated Google account does not match the registered branch email.");

        // A shared Viewer may be allowed to read the folder without being allowed
        // to enumerate its permission list. Verify effective access through metadata.
        var request = drive.Files.Get(folderId);
        request.Fields = "id,mimeType,owners(emailAddress),capabilities(canEdit)";
        var folder = await request.ExecuteAsync(ct);
        EnsureFolderOwner(folder, AdminEmail);
        if (!string.Equals(folder.MimeType, "application/vnd.google-apps.folder", StringComparison.OrdinalIgnoreCase) ||
            folder.Capabilities?.CanEdit != false)
            throw new UnauthorizedAccessException("The branch must have Viewer (read-only) access to the Admin central reference folder.");
    }

    private static async Task<string> CreateJsonFileAsync(DriveService drive, DriveFile metadata, byte[] bytes, CancellationToken ct)
    {
        await using var stream = new MemoryStream(bytes, writable: false);
        var upload = drive.Files.Create(metadata, stream, JsonMimeType);
        upload.Fields = "id,name,mimeType,parents,appProperties";
        await upload.UploadAsync(ct);
        return upload.ResponseBody?.Id ?? throw new InvalidOperationException("Google Drive did not return the uploaded release file ID.");
    }

    private static async Task CreateOrReplaceJsonFileAsync(DriveService drive, string folderId, string name, byte[] bytes, CancellationToken ct)
    {
        var existing = await FindFileAsync(drive, folderId, name, ct);
        var metadata = new DriveFile { Name = name, MimeType = JsonMimeType };
        await using var stream = new MemoryStream(bytes, writable: false);
        if (existing is null)
        {
            metadata.Parents = [folderId];
            var create = drive.Files.Create(metadata, stream, JsonMimeType);
            create.Fields = "id,name";
            await create.UploadAsync(ct);
            if (create.ResponseBody?.Id is null) throw new InvalidOperationException("Google Drive did not create the current reference pointer.");
        }
        else
        {
            var update = drive.Files.Update(metadata, existing.Id, stream, JsonMimeType);
            update.Fields = "id,name";
            await update.UploadAsync(ct);
            if (update.ResponseBody?.Id is null) throw new InvalidOperationException("Google Drive did not update the current reference pointer.");
        }
    }

    private static async Task<DriveFile?> FindFileAsync(DriveService drive, string folderId, string name, CancellationToken ct)
    {
        var escaped = name.Replace("\\", "\\\\").Replace("'", "\\'");
        var list = drive.Files.List();
        list.Q = $"name='{escaped}' and '{folderId}' in parents and trashed=false";
        list.PageSize = 100;
        list.Fields = "files(id,name,mimeType,owners(emailAddress))";
        var result = await list.ExecuteAsync(ct);
        return result.Files?.FirstOrDefault();
    }

    private static async Task<byte[]> DownloadBytesAsync(DriveService drive, string fileId, CancellationToken ct)
    {
        await using var memory = new MemoryStream();
        await drive.Files.Get(fileId).DownloadAsync(memory, ct);
        return memory.ToArray();
    }

    private static async Task InsertReferenceAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, MasterCode item, string now, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {table}(Code,Description,UpdatedAt) VALUES($code,$description,$at);";
        command.Parameters.AddWithValue("$code", item.Code);
        command.Parameters.AddWithValue("$description", (object?)item.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static List<MasterCode> Normalize(IEnumerable<MasterCode> rows) => rows
        .Select(x => x with { Code = CodeNormalizer.Normalize(x.Code) })
        .Where(x => x.Code.Length > 0)
        .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First())
        .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static string NormalizeEmail(string email)
    {
        email = (email ?? "").Trim();
        try { return new System.Net.Mail.MailAddress(email).Address; }
        catch { throw new ArgumentException("A valid branch Google email address is required.", nameof(email)); }
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record RegistryDocument(int SchemaVersion, string UpdatedAt, string UpdatedBy,
        IReadOnlyList<CentralBranchRegistryEntry> Branches);
    private sealed record PointerDocument(string Version, string PublishedAt, string ReleaseFileId, string Sha256, int MasterCount, int MilkCount);
    private sealed record ReleaseDocument(string Version, string PublishedAt, string PublishedBy, int MasterCount, int MilkCount,
        IReadOnlyList<MasterCode> Master, IReadOnlyList<MasterCode> Milk);
}
