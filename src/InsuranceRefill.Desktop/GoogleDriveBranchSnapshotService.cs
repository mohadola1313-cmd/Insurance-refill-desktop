using System.IO;
using System.Security.Cryptography;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using InsuranceRefill.Core;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace InsuranceRefill.Desktop;

/// <summary>
/// Stores branch cloud snapshots in the branch's dedicated folder inside the Admin-owned Drive.
/// The branch has Writer access only to its own folder; Admin retains ownership and oversight.
/// </summary>
public sealed class GoogleDriveBranchSnapshotService(
    BranchCloudSnapshotService localSnapshots,
    GoogleDriveCentralReferenceSyncService central)
{
    private const string SnapshotMimeType = "application/gzip";
    private const string SnapshotContentType = "branch-cloud-snapshot";
    private const long MaxSnapshotBytes = 10L * 1024 * 1024;

    public async Task<BranchCloudSnapshotInfo?> GetRemoteSnapshotAsync(
        string branch, string branchEmail, CancellationToken ct = default)
    {
        var folderId = await central.GetApprovedBranchFolderIdAsync(branch, branchEmail, ct);
        var drive = await central.ConnectBranchWriteAsync(branchEmail, ct);
        return await FindLatestAsync(drive, folderId, branch, ct);
    }

    public async Task<BranchCloudSnapshotInfo?> GetAdminRemoteSnapshotAsync(
        string branch, CancellationToken ct = default)
    {
        var folderId = await central.GetAdminBranchFolderIdAsync(branch, ct);
        var drive = await central.ConnectAdminDriveAsync(ct);
        return await FindLatestAsync(drive, folderId, branch, ct);
    }

    public async Task<BranchCloudSnapshotInfo> UploadCurrentAsync(
        string branch, string branchEmail, string updatedBy, CancellationToken ct = default)
    {
        var folderId = await central.GetApprovedBranchFolderIdAsync(branch, branchEmail, ct);
        var drive = await central.ConnectBranchWriteAsync(branchEmail, ct);
        return await UploadCoreAsync(drive, folderId, branch, updatedBy, ct);
    }

    public async Task<BranchCloudSnapshotInfo> UploadAdminSnapshotAsync(
        string branch, string updatedBy, CancellationToken ct = default)
    {
        var folderId = await central.GetAdminBranchFolderIdAsync(branch, ct);
        var drive = await central.ConnectAdminDriveAsync(ct);
        return await UploadCoreAsync(drive, folderId, branch, updatedBy, ct);
    }

    public async Task DownloadRemoteAsync(
        BranchCloudSnapshotInfo remote, string branchEmail, CancellationToken ct = default)
    {
        var folderId = await central.GetApprovedBranchFolderIdAsync(remote.Branch, branchEmail, ct);
        var drive = await central.ConnectBranchWriteAsync(branchEmail, ct);
        await DownloadCoreAsync(drive, folderId, remote, ct);
    }

    public async Task DownloadAdminRemoteAsync(BranchCloudSnapshotInfo remote, CancellationToken ct = default)
    {
        var folderId = await central.GetAdminBranchFolderIdAsync(remote.Branch, ct);
        var drive = await central.ConnectAdminDriveAsync(ct);
        await DownloadCoreAsync(drive, folderId, remote, ct);
    }

    private async Task<BranchCloudSnapshotInfo> UploadCoreAsync(
        DriveService drive, string folderId, string branch, string updatedBy, CancellationToken ct)
    {
        branch = NormalizeBranch(branch);
        var package = await localSnapshots.CreateSnapshotPackageAsync(branch, ct);
        if (package.SizeBytes <= 0 || package.SizeBytes > MaxSnapshotBytes)
            throw new InvalidOperationException("The branch cloud snapshot is empty or exceeds the 10 MB safety limit.");

        var version = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8];
        var updatedAt = DateTimeOffset.UtcNow.ToString("O");
        var metadata = new DriveFile
        {
            Name = $".{SafeFilePart(branch)}-{version}.staging.db.gz",
            MimeType = SnapshotMimeType,
            Parents = [folderId],
            AppProperties = BuildProperties(branch, version, package.Sha256, package.SizeBytes, updatedAt, updatedBy)
        };

        string? uploadedId = null;
        var committed = false;
        try
        {
            await using var stream = new MemoryStream(package.Data, writable: false);
            var upload = drive.Files.Create(metadata, stream, SnapshotMimeType);
            upload.Fields = "id,name,parents,appProperties";
            await upload.UploadAsync(ct);
            uploadedId = upload.ResponseBody?.Id
                ?? throw new InvalidOperationException("Google Drive did not return the uploaded branch snapshot ID.");

            var verified = await DownloadBytesAsync(drive, uploadedId, ct);
            if (verified.LongLength != package.SizeBytes ||
                !string.Equals(Sha256(verified), package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The uploaded branch snapshot failed SHA-256 or size verification.");

            var promote = new DriveFile
            {
                Name = "branch-cloud-snapshot-latest.db.gz",
                AppProperties = BuildProperties(branch, version, package.Sha256, package.SizeBytes, updatedAt, updatedBy)
            };
            var promoteRequest = drive.Files.Update(promote, uploadedId);
            promoteRequest.Fields = "id,name,parents,appProperties";
            await promoteRequest.ExecuteAsync(ct);
            await localSnapshots.SaveStateAsync(branch, version, package.Sha256, ct);
            committed = true;

            // Keep the previous verified snapshot until the new one has been uploaded,
            // read back, promoted, and committed to local synchronization state.
            try
            {
                var previous = await ListSnapshotsAsync(drive, folderId, branch, ct);
                foreach (var item in previous.Where(x => !string.Equals(x.Id, uploadedId, StringComparison.Ordinal)))
                {
                    try { await drive.Files.Delete(item.Id).ExecuteAsync(ct); } catch { }
                }
            }
            catch { /* Cleanup failure must not invalidate the committed snapshot. */ }

            return new BranchCloudSnapshotInfo(branch, version, package.SizeBytes, package.Sha256,
                updatedAt, updatedBy, uploadedId);
        }
        catch
        {
            if (!committed && !string.IsNullOrWhiteSpace(uploadedId))
            {
                try { await drive.Files.Delete(uploadedId).ExecuteAsync(CancellationToken.None); } catch { }
            }
            throw;
        }
    }

    private async Task DownloadCoreAsync(
        DriveService drive, string folderId, BranchCloudSnapshotInfo remote, CancellationToken ct)
    {
        var branch = NormalizeBranch(remote.Branch);
        if (string.IsNullOrWhiteSpace(remote.ObjectPath))
            throw new InvalidDataException("The branch snapshot does not contain a Drive file ID.");

        var getMetadata = drive.Files.Get(remote.ObjectPath);
        getMetadata.Fields = "id,parents,appProperties";
        var metadata = await getMetadata.ExecuteAsync(ct);
        if (metadata.Parents?.Contains(folderId, StringComparer.Ordinal) != true ||
            metadata.AppProperties is null ||
            !metadata.AppProperties.TryGetValue("contentType", out var contentType) || contentType != SnapshotContentType ||
            !metadata.AppProperties.TryGetValue("branch", out var storedBranch) ||
            !string.Equals(storedBranch, branch, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The selected Drive file is not a snapshot belonging to this branch.");

        var package = await DownloadBytesAsync(drive, remote.ObjectPath, ct);
        if (package.LongLength != remote.SizeBytes ||
            !string.Equals(Sha256(package), remote.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Drive snapshot hash or size does not match its metadata. The local database was not changed.");

        await localSnapshots.ApplySnapshotPackageAsync(branch, package, ct);
        await localSnapshots.SaveStateAsync(branch, remote.Version, remote.Sha256, ct);
    }

    private static async Task<BranchCloudSnapshotInfo?> FindLatestAsync(
        DriveService drive, string folderId, string branch, CancellationToken ct)
    {
        var items = await ListSnapshotsAsync(drive, folderId, branch, ct);
        var latest = items.OrderByDescending(x => ReadProperty(x, "updatedAt"))
            .FirstOrDefault();
        if (latest is null) return null;

        var version = ReadProperty(latest, "version");
        var hash = ReadProperty(latest, "sha256");
        var updatedAt = ReadProperty(latest, "updatedAt");
        var updatedBy = ReadProperty(latest, "updatedBy");
        if (!long.TryParse(ReadProperty(latest, "sizeBytes"), out var size) || size <= 0 || size > MaxSnapshotBytes ||
            string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(hash) || hash.Length != 64)
            throw new InvalidDataException("The latest Drive snapshot metadata is incomplete or invalid.");

        return new BranchCloudSnapshotInfo(branch, version, size, hash, updatedAt, updatedBy, latest.Id!);
    }

    private static async Task<List<DriveFile>> ListSnapshotsAsync(
        DriveService drive, string folderId, string branch, CancellationToken ct)
    {
        var list = drive.Files.List();
        list.Q = $"'{folderId}' in parents and trashed=false";
        list.PageSize = 1000;
        list.Fields = "files(id,name,parents,appProperties),nextPageToken";
        var result = await list.ExecuteAsync(ct);
        return (result.Files ?? []).Where(file =>
            file.AppProperties is not null &&
            file.AppProperties.TryGetValue("application", out var app) && app == "InsuranceRefillDesktop" &&
            file.AppProperties.TryGetValue("contentType", out var type) && type == SnapshotContentType &&
            file.AppProperties.TryGetValue("branch", out var value) &&
            string.Equals(value, branch, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static Dictionary<string, string> BuildProperties(
        string branch, string version, string hash, long size, string updatedAt, string updatedBy) => new()
    {
        ["application"] = "InsuranceRefillDesktop",
        ["contentType"] = SnapshotContentType,
        ["branch"] = branch,
        ["version"] = version,
        ["sha256"] = hash,
        ["sizeBytes"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["updatedAt"] = updatedAt,
        ["updatedBy"] = updatedBy
    };

    private static string ReadProperty(DriveFile file, string name) =>
        file.AppProperties is not null && file.AppProperties.TryGetValue(name, out var value) ? value : "";

    private static async Task<byte[]> DownloadBytesAsync(DriveService drive, string fileId, CancellationToken ct)
    {
        await using var memory = new MemoryStream();
        await drive.Files.Get(fileId).DownloadAsync(memory, ct);
        return memory.ToArray();
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string NormalizeBranch(string branch)
    {
        branch = (branch ?? "").Trim();
        if (branch.Length is < 2 or > 50 || branch.Any(ch => char.IsControl(ch) || ch is '/' or '\\'))
            throw new ArgumentException("A valid branch name is required.", nameof(branch));
        return branch;
    }

    private static string SafeFilePart(string value) =>
        string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
}
