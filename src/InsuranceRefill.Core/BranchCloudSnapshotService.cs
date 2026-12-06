using System.IO.Compression;
using System.Security.Cryptography;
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

    private async Task SanitizeSnapshotDatabaseAsync(string dbPath,string branch,CancellationToken ct)
    {
        await using var c=new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource=dbPath,
            ForeignKeys=true,
            Pooling=false
        }.ToString());
        await c.OpenAsync(ct);

        var hasMedicalDocuments=await TableExistsAsync(c,"MedicalDocuments",null,ct);
        var hasMedicalQueue=await TableExistsAsync(c,"MedicalDocumentSyncQueue",null,ct);
        if(hasMedicalDocuments!=hasMedicalQueue)
            throw new InvalidOperationException("The source database contains an incomplete medical-document schema; a branch snapshot was not created.");

        await using (var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct))
        {
            if(hasMedicalQueue)
            {
                await ExecuteBranchCleanupAsync(c,tx,"""
                    DELETE FROM MedicalDocumentSyncQueue
                    WHERE NOT EXISTS(
                        SELECT 1 FROM MedicalDocuments d
                        WHERE d.DocumentID=MedicalDocumentSyncQueue.DocumentID
                          AND UPPER(TRIM(COALESCE(d.Branch,'')))=UPPER(TRIM($branch))
                    );
                    """,branch,ct);
            }

            foreach(var sql in new[]{
                """
                DELETE FROM PurchaseLineOverrides
                WHERE NOT EXISTS(
                    SELECT 1 FROM PurchaseLines p
                    WHERE p.PurchaseLineKey=PurchaseLineOverrides.PurchaseLineKey
                      AND UPPER(TRIM(COALESCE(p.Branch,'')))=UPPER(TRIM($branch))
                );
                """,
                "DELETE FROM FollowUp WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                "DELETE FROM LegacyFollowUpRows WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                "DELETE FROM SavedPrescriptions WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                "DELETE FROM PurchaseLines WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                "DELETE FROM Users;",
                "DELETE FROM BranchDriveBackupState WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                "DELETE FROM BranchCloudSnapshotState WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                "DELETE FROM ImportRuns;",
                "DELETE FROM MasterRefreshRuns;",
                "DELETE FROM MilkRefreshRuns;",
                "DELETE FROM LegacyMigrationRuns;"
            })
            {
                await ExecuteBranchCleanupAsync(c,tx,sql,branch,ct);
            }

            if(hasMedicalDocuments)
            {
                await ExecuteBranchCleanupAsync(c,tx,
                    "DELETE FROM MedicalDocuments WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                    branch,ct);

                var foreignDocuments=await ScalarLongAsync(c,tx,
                    "SELECT COUNT(*) FROM MedicalDocuments WHERE UPPER(TRIM(COALESCE(Branch,'')))<>UPPER(TRIM($branch));",
                    branch,ct);
                var queueOutsideBranch=await ScalarLongAsync(c,tx,"""
                    SELECT COUNT(*) FROM MedicalDocumentSyncQueue q
                    WHERE NOT EXISTS(
                        SELECT 1 FROM MedicalDocuments d
                        WHERE d.DocumentID=q.DocumentID
                          AND UPPER(TRIM(COALESCE(d.Branch,'')))=UPPER(TRIM($branch))
                    );
                    """,branch,ct);
                if(foreignDocuments!=0||queueOutsideBranch!=0)
                    throw new InvalidOperationException(
                        $"Branch snapshot medical isolation failed. Foreign medical documents={foreignDocuments}; queue rows outside branch or orphaned={queueOutsideBranch}.");
            }

            await using(var metadata=c.CreateCommand())
            {
                metadata.Transaction=tx;
                metadata.CommandText="DELETE FROM BranchSnapshotMetadata; INSERT INTO BranchSnapshotMetadata(Id,Branch,FormatVersion) VALUES(1,$branch,'1');";
                metadata.Parameters.AddWithValue("$branch",branch);
                await metadata.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }

        // The compressed package contains only the main database file. Checkpoint
        // and leave WAL mode only after the sanitizing transaction is disposed.
        await using(var checkpoint=c.CreateCommand())
        {
            checkpoint.CommandText="PRAGMA wal_checkpoint(TRUNCATE);";
            await using var reader=await checkpoint.ExecuteReaderAsync(ct);
            if(await reader.ReadAsync(ct)&&reader.GetInt64(0)!=0)
                throw new InvalidOperationException("SQLite WAL checkpoint was busy; the sanitized snapshot was not packaged.");
        }
        await using(var journalMode=c.CreateCommand())
        {
            journalMode.CommandText="PRAGMA journal_mode=DELETE;";
            var mode=Convert.ToString(await journalMode.ExecuteScalarAsync(ct));
            if(!string.Equals(mode,"delete",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Could not finalize the sanitized snapshot journal mode (actual mode: {mode}).");
        }
    }

    private static async Task ExecuteBranchCleanupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string branch,
        CancellationToken ct)
    {
        await using var command=connection.CreateCommand();
        command.Transaction=transaction;
        command.CommandText=sql;
        command.Parameters.AddWithValue("$branch",branch);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarLongAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string branch,
        CancellationToken ct)
    {
        await using var command=connection.CreateCommand();
        command.Transaction=transaction;
        command.CommandText=sql;
        command.Parameters.AddWithValue("$branch",branch);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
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
          (SELECT COUNT(*) FROM BranchSnapshotMetadata WHERE Branch=$branch COLLATE NOCASE),
          (SELECT COUNT(*) FROM BranchCloudSnapshotState WHERE Branch<>$branch COLLATE NOCASE);
        """;
        cmd.Parameters.AddWithValue("$branch",branch);
        long purchaseOther,followOther,legacyOther,prescriptionOther,users,metadataRows,matchingMetadata,cloudStateOther;
        await using(var rd=await cmd.ExecuteReaderAsync(ct))
        {
          if(!await rd.ReadAsync(ct))throw new InvalidOperationException("Downloaded snapshot validation returned no result.");
          purchaseOther=rd.GetInt64(0);
          followOther=rd.GetInt64(1);
          legacyOther=rd.GetInt64(2);
          prescriptionOther=rd.GetInt64(3);
          users=rd.GetInt64(4);
          metadataRows=rd.GetInt64(5);
          matchingMetadata=rd.GetInt64(6);
          cloudStateOther=rd.GetInt64(7);
        }

        var hasMedicalDocuments=await TableExistsAsync(c,"MedicalDocuments",null,ct);
        var hasMedicalQueue=await TableExistsAsync(c,"MedicalDocumentSyncQueue",null,ct);
        if(hasMedicalDocuments!=hasMedicalQueue)
            throw new InvalidOperationException("The downloaded branch snapshot contains an incomplete medical-document schema and was not applied.");
        long medicalDocumentsOther=0,medicalQueueOutsideBranch=0;
        if(hasMedicalDocuments)
        {
          var medical=c.CreateCommand();
          medical.CommandText="SELECT COUNT(*) FROM MedicalDocuments WHERE Branch<>$branch COLLATE NOCASE;";
          medical.Parameters.AddWithValue("$branch",branch);
          medicalDocumentsOther=Convert.ToInt64(await medical.ExecuteScalarAsync(ct));

          var queue=c.CreateCommand();
          queue.CommandText="""
          SELECT COUNT(*)
          FROM MedicalDocumentSyncQueue q
          WHERE NOT EXISTS(
            SELECT 1 FROM MedicalDocuments d
            WHERE d.DocumentID=q.DocumentID AND d.Branch=$branch COLLATE NOCASE
          );
          """;
          queue.Parameters.AddWithValue("$branch",branch);
          medicalQueueOutsideBranch=Convert.ToInt64(await queue.ExecuteScalarAsync(ct));
        }

        if(purchaseOther!=0||followOther!=0||legacyOther!=0||prescriptionOther!=0||users!=0||
           (metadataRows>0&&matchingMetadata!=1)||cloudStateOther!=0||
           medicalDocumentsOther!=0||medicalQueueOutsideBranch!=0)
            throw new InvalidOperationException(
              $"The downloaded branch snapshot failed isolation validation and was not applied. PurchaseLines outside branch={purchaseOther}, FollowUp outside branch={followOther}, LegacyFollowUpRows outside branch={legacyOther}, SavedPrescriptions outside branch={prescriptionOther}, Users={users}, branch metadata rows={metadataRows}, matching branch metadata={matchingMetadata}, BranchCloudSnapshotState outside branch={cloudStateOther}, MedicalDocuments outside branch={medicalDocumentsOther}, MedicalDocumentSyncQueue outside branch or orphaned={medicalQueueOutsideBranch}.");
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection c,string table,SqliteTransaction? tx,CancellationToken ct)
    {
        var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$name",table);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct))>0;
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
              // A previous restore or manual cleanup may have left orphaned overrides.
              // Remove keys supplied by this branch snapshot before inserting its overrides;
              // PurchaseLineKey is globally branch-scoped, so other branches remain untouched.
              "DELETE FROM PurchaseLineOverrides WHERE PurchaseLineKey IN (SELECT PurchaseLineKey FROM cloud_snapshot.PurchaseLineOverrides);",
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
