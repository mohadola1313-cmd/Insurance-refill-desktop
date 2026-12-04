using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed record BranchCloudSnapshotInfo(
    string Branch,string Version,long SizeBytes,string Sha256,string UpdatedAt,string UpdatedBy,string ObjectPath);

public sealed record BranchCloudSnapshotState(
    string Branch,string BaseCloudVersion,string LastLocalHash);

public sealed class BranchCloudSnapshotService(Database database)
{
    private readonly Database _database=database;
    private const long MaxSnapshotBytes=10*1024*1024;
    private const long MaxLocalBackupBytes=250*1024*1024;

    public async Task<BranchCloudSnapshotState?> GetStateAsync(string branch,CancellationToken ct=default)
    {
        await using var c=await _database.OpenAsync(ct);
        var cmd=c.CreateCommand();
        cmd.CommandText="SELECT Branch,BaseCloudVersion,LastLocalHash FROM BranchCloudSnapshotState WHERE Branch=$branch LIMIT 1;";
        cmd.Parameters.AddWithValue("$branch",NormalizeBranch(branch));
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct))return null;
        return new BranchCloudSnapshotState(rd.GetString(0),rd.GetString(1),rd.GetString(2));
    }

    public async Task SaveStateAsync(string branch,string baseCloudVersion,string lastLocalHash,CancellationToken ct=default)
    {
        await using var c=await _database.OpenAsync(ct);
        var cmd=c.CreateCommand();
        cmd.CommandText="""
        INSERT INTO BranchCloudSnapshotState(Branch,BaseCloudVersion,LastLocalHash,UpdatedAt)
        VALUES($branch,$version,$hash,$at)
        ON CONFLICT(Branch) DO UPDATE SET
          BaseCloudVersion=excluded.BaseCloudVersion,
          LastLocalHash=excluded.LastLocalHash,
          UpdatedAt=excluded.UpdatedAt;
        """;
        cmd.Parameters.AddWithValue("$branch",NormalizeBranch(branch));
        cmd.Parameters.AddWithValue("$version",baseCloudVersion);
        cmd.Parameters.AddWithValue("$hash",lastLocalHash);
        cmd.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task<(byte[] Data,string Sha256,long SizeBytes)> CreateSnapshotPackageAsync(string branch,CancellationToken ct=default)=>
        CreateSnapshotPackageCoreAsync(branch,true,ct);

    public Task<(byte[] Data,string Sha256,long SizeBytes)> CreateLocalBackupPackageAsync(string branch,CancellationToken ct=default)=>
        CreateSnapshotPackageCoreAsync(branch,false,ct);

    private async Task<(byte[] Data,string Sha256,long SizeBytes)> CreateSnapshotPackageCoreAsync(string branch,bool enforceCloudLimit,CancellationToken ct)
    {
        branch=NormalizeBranch(branch);
        var root=Path.Combine(Path.GetTempPath(),"InsuranceRefill-GoogleDrive","CloudSnapshots",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dbPath=Path.Combine(root,"snapshot.db");
        var packagePath=Path.Combine(root,"snapshot.db.gz");
        try
        {
            await _database.BackupToAsync(dbPath,ct);
            await SanitizeSnapshotDatabaseAsync(dbPath,branch,ct);
            await using(var input=new FileStream(dbPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            await using(var output=new FileStream(packagePath,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            await using(var gzip=new GZipStream(output,CompressionLevel.Optimal))
                await input.CopyToAsync(gzip,ct);
            var info=new FileInfo(packagePath);
            var sizeLimit=enforceCloudLimit?MaxSnapshotBytes:MaxLocalBackupBytes;
            if(info.Length>sizeLimit)
                throw new InvalidOperationException($"The branch backup is {info.Length:N0} bytes, which exceeds the {sizeLimit:N0}-byte safety limit.");
            var data=await File.ReadAllBytesAsync(packagePath,ct);
            var hash=Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            return (data,hash,data.LongLength);
        }
        finally
        {
            try{Directory.Delete(root,true);}catch{}
        }
    }

    public Task ApplySnapshotPackageAsync(string branch,byte[] package,CancellationToken ct=default)=>
        ApplySnapshotPackageCoreAsync(branch,package,true,ct);

    public Task ApplyLocalBackupPackageAsync(string branch,byte[] package,CancellationToken ct=default)=>
        ApplySnapshotPackageCoreAsync(branch,package,false,ct);

    private async Task ApplySnapshotPackageCoreAsync(string branch,byte[] package,bool enforceCloudLimit,CancellationToken ct)
    {
        branch=NormalizeBranch(branch);
        var sizeLimit=enforceCloudLimit?MaxSnapshotBytes:MaxLocalBackupBytes;
        if(package.LongLength>sizeLimit)throw new InvalidOperationException($"The branch backup exceeds the {sizeLimit:N0}-byte safety limit.");
        var root=Path.Combine(Path.GetTempPath(),"InsuranceRefill-GoogleDrive","CloudSnapshots",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var packagePath=Path.Combine(root,"snapshot.db.gz");
        var dbPath=Path.Combine(root,"snapshot.db");
        try
        {
            await File.WriteAllBytesAsync(packagePath,package,ct);
            await using(var input=new FileStream(packagePath,FileMode.Open,FileAccess.Read,FileShare.Read))
            await using(var gzip=new GZipStream(input,CompressionMode.Decompress))
            await using(var output=new FileStream(dbPath,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                await gzip.CopyToAsync(output,ct);
            await EnsureSnapshotSchemaAsync(dbPath,ct);
            await ValidateSnapshotDatabaseAsync(dbPath,branch,ct);

            var safety=Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InsuranceRefill-GoogleDrive","Backups",
                $"before-cloud-download-{SanitizeFilePart(branch)}-{DateTime.Now:yyyyMMdd-HHmmss}.db");
            await _database.BackupToAsync(safety,ct);
            await ReplaceBranchDataFromSnapshotAsync(dbPath,branch,ct);
        }
        finally
        {
            try{Directory.Delete(root,true);}catch{}
        }
    }

    public async Task<BranchCloudSnapshotInfo?> GetRemoteSnapshotAsync(FirebaseRestClient firebase,string branch,string idToken,CancellationToken ct=default)
    {
        branch=NormalizeBranch(branch);
        var fields=await firebase.GetDocumentAsync($"desktopPortalBranchSnapshots/{branch}",idToken,ct);
        if(fields is null)return null;
        return ReadSnapshotInfo(fields,branch);
    }

    public async Task<BranchCloudSnapshotInfo> UploadCurrentAsync(FirebaseRestClient firebase,string branch,string idToken,string updatedBy,CancellationToken ct=default)
    {
        branch=NormalizeBranch(branch);
        var package=await CreateSnapshotPackageAsync(branch,ct);
        var version=DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff")+"-"+Guid.NewGuid().ToString("N")[..8];
        var objectPath=BuildObjectPath(branch);
        await firebase.PutStorageObjectAsync(objectPath,package.Data,"application/gzip",idToken,ct);
        var fields=FirebaseRestClient.EncodeFields([
            new KeyValuePair<string,object?>("branch",branch),
            new KeyValuePair<string,object?>("version",version),
            new KeyValuePair<string,object?>("sha256",package.Sha256),
            new KeyValuePair<string,object?>("sizeBytes",package.SizeBytes),
            new KeyValuePair<string,object?>("updatedAt",DateTimeOffset.UtcNow.ToString("O")),
            new KeyValuePair<string,object?>("updatedBy",updatedBy),
            new KeyValuePair<string,object?>("objectPath",objectPath)
        ]);
        await firebase.PatchDocumentAsync($"desktopPortalBranchSnapshots/{branch}",fields,idToken,ct);
        await SaveStateAsync(branch,version,package.Sha256,ct);
        return new BranchCloudSnapshotInfo(branch,version,package.SizeBytes,package.Sha256,
            DateTimeOffset.UtcNow.ToString("O"),updatedBy,objectPath);
    }

    public async Task DownloadRemoteAsync(FirebaseRestClient firebase,BranchCloudSnapshotInfo remote,string idToken,CancellationToken ct=default)
    {
        var package=await firebase.GetStorageObjectAsync(remote.ObjectPath,idToken,ct);
        var hash=Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
        if(!string.Equals(hash,remote.Sha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The cloud snapshot hash does not match its metadata. The download was rejected.");
        if(package.LongLength!=remote.SizeBytes)
            throw new InvalidOperationException("The cloud snapshot size does not match its metadata. The download was rejected.");
        await ApplySnapshotPackageAsync(remote.Branch,package,ct);
        await SaveStateAsync(remote.Branch,remote.Version,remote.Sha256,ct);
    }

    private static BranchCloudSnapshotInfo ReadSnapshotInfo(JsonObject fields,string expectedBranch)
    {
        static string Required(JsonObject o,string name)
        {
            var value=o[name]?.GetValue<string>();
            if(string.IsNullOrWhiteSpace(value))throw new InvalidOperationException($"Cloud snapshot metadata is missing {name}.");
            return value;
        }
        var branch=Required(fields,"branch");
        if(!string.Equals(branch,expectedBranch,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cloud snapshot branch does not match the signed-in branch.");
        var version=Required(fields,"version");
        var hash=Required(fields,"sha256");
        var objectPath=Required(fields,"objectPath");
        var updatedAt=Required(fields,"updatedAt");
        var updatedBy=Required(fields,"updatedBy");
        var sizeNode=fields["sizeBytes"]?.GetValue<long>()??0;
        if(sizeNode<=0||sizeNode>MaxSnapshotBytes)throw new InvalidOperationException("Cloud snapshot metadata contains an invalid size.");
        return new BranchCloudSnapshotInfo(branch,version,sizeNode,hash,updatedAt,updatedBy,objectPath);
    }

    public static string BuildObjectPath(string branch)=>$"branchSnapshots/{NormalizeBranch(branch)}/snapshot.db.gz";

    private async Task SanitizeSnapshotDatabaseAsync(string dbPath,string branch,CancellationToken ct)
    {
        await using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,ForeignKeys=true}.ToString());
        await c.OpenAsync(ct);
        await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
        var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$branch",branch);
        foreach(var sql in new[]{
          "DELETE FROM PurchaseLineOverrides WHERE PurchaseLineKey NOT IN (SELECT PurchaseLineKey FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE);",
          "DELETE FROM FollowUp WHERE Branch<>$branch COLLATE NOCASE;",
          "DELETE FROM LegacyFollowUpRows WHERE Branch<>$branch COLLATE NOCASE;",
          "DELETE FROM SavedPrescriptions WHERE Branch<>$branch COLLATE NOCASE;",
          "DELETE FROM PurchaseLines WHERE Branch<>$branch COLLATE NOCASE;",
          "DELETE FROM Users;",
          "DELETE FROM BranchDriveBackupState WHERE Branch<>$branch COLLATE NOCASE;",
          "DELETE FROM ImportRuns;",
          "DELETE FROM MasterRefreshRuns;",
          "DELETE FROM MilkRefreshRuns;",
          "DELETE FROM LegacyMigrationRuns;"
        })
        {
          cmd.CommandText=sql;
          await cmd.ExecuteNonQueryAsync(ct);
        }
        cmd.CommandText="DELETE FROM BranchSnapshotMetadata; INSERT INTO BranchSnapshotMetadata(Id,Branch,FormatVersion) VALUES(1,$branch,'1');";
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        var checkpoint=c.CreateCommand();
        checkpoint.CommandText="PRAGMA wal_checkpoint(TRUNCATE);";
        await checkpoint.ExecuteNonQueryAsync(ct);
        checkpoint.CommandText="PRAGMA journal_mode=DELETE;";
        await checkpoint.ExecuteNonQueryAsync(ct);
    }

    private static async Task EnsureSnapshotSchemaAsync(string dbPath,CancellationToken ct)
    {
        await using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,ForeignKeys=true}.ToString());
        await c.OpenAsync(ct);
        var check=c.CreateCommand();
        check.CommandText="PRAGMA table_info(PurchaseLines);";
        var hasPayerCode=false;
        await using(var rd=await check.ExecuteReaderAsync(ct))
            while(await rd.ReadAsync(ct))
                if(string.Equals(rd.GetString(1),"NphiesPayerCode",StringComparison.OrdinalIgnoreCase)){hasPayerCode=true;break;}
        if(!hasPayerCode)
        {
            var alter=c.CreateCommand();
            alter.CommandText="ALTER TABLE PurchaseLines ADD COLUMN NphiesPayerCode TEXT NOT NULL DEFAULT '';"; 
            await alter.ExecuteNonQueryAsync(ct);
        }
        var metadata=c.CreateCommand();
        metadata.CommandText="CREATE TABLE IF NOT EXISTS BranchSnapshotMetadata(Id INTEGER PRIMARY KEY CHECK(Id=1),Branch TEXT NOT NULL,FormatVersion TEXT NOT NULL DEFAULT '1');";
        await metadata.ExecuteNonQueryAsync(ct);
    }

    private async Task ValidateSnapshotDatabaseAsync(string dbPath,string branch,CancellationToken ct)
    {
        await using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Mode=SqliteOpenMode.ReadOnly,ForeignKeys=true}.ToString());
        await c.OpenAsync(ct);
        var cmd=c.CreateCommand();
        cmd.CommandText="""
        SELECT
          (SELECT COUNT(*) FROM PurchaseLines WHERE Branch<>$branch COLLATE NOCASE),
          (SELECT COUNT(*) FROM FollowUp WHERE Branch<>$branch COLLATE NOCASE),
          (SELECT COUNT(*) FROM LegacyFollowUpRows WHERE Branch<>$branch COLLATE NOCASE),
          (SELECT COUNT(*) FROM SavedPrescriptions WHERE Branch<>$branch COLLATE NOCASE),
          (SELECT COUNT(*) FROM Users),
          (SELECT COUNT(*) FROM BranchSnapshotMetadata),
          (SELECT COUNT(*) FROM BranchSnapshotMetadata WHERE Branch=$branch COLLATE NOCASE);
        """;
        cmd.Parameters.AddWithValue("$branch",branch);
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct))throw new InvalidOperationException("Downloaded snapshot validation returned no result.");
        var purchaseOther=rd.GetInt64(0);
        var followOther=rd.GetInt64(1);
        var legacyOther=rd.GetInt64(2);
        var prescriptionOther=rd.GetInt64(3);
        var users=rd.GetInt64(4);
        var metadataRows=rd.GetInt64(5);
        var matchingMetadata=rd.GetInt64(6);
        if(purchaseOther!=0||followOther!=0||legacyOther!=0||prescriptionOther!=0||users!=0||(metadataRows>0&&matchingMetadata!=1))
            throw new InvalidOperationException($"The downloaded branch snapshot failed isolation validation and was not applied. PurchaseLines outside branch={purchaseOther}, FollowUp outside branch={followOther}, LegacyFollowUpRows outside branch={legacyOther}, SavedPrescriptions outside branch={prescriptionOther}, Users={users}, branch metadata rows={metadataRows}, matching branch metadata={matchingMetadata}.");
    }

    private async Task ReplaceBranchDataFromSnapshotAsync(string dbPath,string branch,CancellationToken ct)
    {
        await using var c=await _database.OpenAsync(ct);
        var attach=c.CreateCommand();
        attach.CommandText="ATTACH DATABASE $snapshot AS cloud_snapshot;";
        attach.Parameters.AddWithValue("$snapshot",dbPath);
        await attach.ExecuteNonQueryAsync(ct);
        await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            var cmd=c.CreateCommand();cmd.Transaction=tx;
            cmd.Parameters.AddWithValue("$branch",branch);
            foreach(var sql in new[]{
              "DELETE FROM PurchaseLineOverrides WHERE PurchaseLineKey IN (SELECT PurchaseLineKey FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE);",
              "DELETE FROM FollowUp WHERE Branch=$branch COLLATE NOCASE;",
              "DELETE FROM LegacyFollowUpRows WHERE Branch=$branch COLLATE NOCASE;",
              "DELETE FROM SavedPrescriptions WHERE Branch=$branch COLLATE NOCASE;",
              "DELETE FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE;",
              "INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Description,NphiesPayerCode,Quantity,PreNetValue,ReceiptNumber,TrxMonth,TrxDate,TrxTime,LoyaltyName,LoyaltyPhone,SourceFile,IsMilk,AverageQuantity,NetValueSum,CalculatedDueDate,PayloadJson,UpdatedAt,AutoStatus) SELECT PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Description,NphiesPayerCode,Quantity,PreNetValue,ReceiptNumber,TrxMonth,TrxDate,TrxTime,LoyaltyName,LoyaltyPhone,SourceFile,IsMilk,AverageQuantity,NetValueSum,CalculatedDueDate,PayloadJson,UpdatedAt,AutoStatus FROM cloud_snapshot.PurchaseLines;",
              "INSERT INTO PurchaseLineOverrides SELECT * FROM cloud_snapshot.PurchaseLineOverrides;",
              "INSERT INTO FollowUp SELECT * FROM cloud_snapshot.FollowUp;",
              "INSERT INTO LegacyFollowUpRows SELECT * FROM cloud_snapshot.LegacyFollowUpRows;",
              "INSERT INTO SavedPrescriptions SELECT * FROM cloud_snapshot.SavedPrescriptions;",
              "INSERT INTO SavedPrescriptionLines(PrescriptionId,ItemCode,Description,Quantity,PreNetValue) SELECT PrescriptionId,ItemCode,Description,Quantity,PreNetValue FROM cloud_snapshot.SavedPrescriptionLines;"
            })
            {
              cmd.CommandText=sql;
              await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            try{await tx.RollbackAsync(ct);}catch{}
            throw;
        }
        finally
        {
            try
            {
                var detach=c.CreateCommand();
                detach.CommandText="DETACH DATABASE cloud_snapshot;";
                await detach.ExecuteNonQueryAsync(ct);
            }catch{}
        }
    }

    private static string NormalizeBranch(string branch)
    {
        branch=(branch??"").Trim();
        if(branch.Length==0)throw new ArgumentException("Branch is required.",nameof(branch));
        if(branch.Any(ch=>ch=='/'||ch=='\\'))throw new ArgumentException("Branch contains an invalid path character.",nameof(branch));
        return branch;
    }

    private static string SanitizeFilePart(string value)
    {
        foreach(var ch in Path.GetInvalidFileNameChars())value=value.Replace(ch,'_');
        return value;
    }
}
