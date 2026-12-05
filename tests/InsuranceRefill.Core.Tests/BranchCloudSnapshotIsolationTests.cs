using System.IO.Compression;
using Microsoft.Data.Sqlite;
using InsuranceRefill.Core;
using Xunit;

namespace InsuranceRefill.Core.Tests;

public sealed class BranchCloudSnapshotIsolationTests
{
    [Fact]
    public async Task SnapshotKeepsOnlyRequestedBranchMedicalDocumentsQueueAndCloudState()
    {
        var sourcePath=TempDb();
        var snapshotPath=TempDb();
        var source=new Database(sourcePath);
        try
        {
            await source.InitializeAsync();
            await new MedicalDocumentsService(source).InitializeAsync();
            await SeedDocumentAsync(source,"doc-b1","B1");
            await SeedDocumentAsync(source,"doc-b2","B2");
            await SeedQueueAsync(source,"queue-b1","doc-b1");
            await SeedQueueAsync(source,"queue-b2","doc-b2");
            await SeedCloudStateAsync(source,"B1");
            await SeedCloudStateAsync(source,"B2");

            var package=await new BranchCloudSnapshotService(source).CreateSnapshotPackageAsync("B1");
            await DecompressAsync(package.Data,snapshotPath);

            await using var snapshot=new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource=snapshotPath,
                Mode=SqliteOpenMode.ReadOnly,
                ForeignKeys=true
            }.ToString());
            await snapshot.OpenAsync();

            Assert.Equal(1L,await ScalarAsync(snapshot,"SELECT COUNT(*) FROM MedicalDocuments;"));
            Assert.Equal(1L,await ScalarAsync(snapshot,"SELECT COUNT(*) FROM MedicalDocuments WHERE Branch='B1';"));
            Assert.Equal(1L,await ScalarAsync(snapshot,"SELECT COUNT(*) FROM MedicalDocumentSyncQueue;"));
            Assert.Equal(1L,await ScalarAsync(snapshot,"SELECT COUNT(*) FROM MedicalDocumentSyncQueue WHERE QueueID='queue-b1';"));
            Assert.Equal(1L,await ScalarAsync(snapshot,"SELECT COUNT(*) FROM BranchCloudSnapshotState;"));
            Assert.Equal(1L,await ScalarAsync(snapshot,"SELECT COUNT(*) FROM BranchCloudSnapshotState WHERE Branch='B1';"));
            Assert.Equal(0L,await ScalarAsync(snapshot,"PRAGMA foreign_key_check;"));
        }
        finally
        {
            DeleteDb(sourcePath);
            DeleteDb(snapshotPath);
        }
    }

    [Fact]
    public async Task ApplyRejectsCrossBranchMedicalRowsAndLeavesTargetUntouched()
    {
        var sourcePath=TempDb();
        var targetPath=TempDb();
        var tamperedPath=TempDb();
        var source=new Database(sourcePath);
        var target=new Database(targetPath);
        try
        {
            await source.InitializeAsync();
            await target.InitializeAsync();
            await new MedicalDocumentsService(source).InitializeAsync();
            await new MedicalDocumentsService(target).InitializeAsync();
            await SeedDocumentAsync(source,"source-b1","B1");
            await SeedDocumentAsync(target,"target-existing","B1");

            var package=await new BranchCloudSnapshotService(source).CreateSnapshotPackageAsync("B1");
            await DecompressAsync(package.Data,tamperedPath);
            await using(var tampered=new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource=tamperedPath,
                ForeignKeys=true,
                Pooling=false
            }.ToString()))
            {
                await tampered.OpenAsync();
                await InsertDocumentAsync(tampered,"injected-b2","B2");
                await InsertQueueAsync(tampered,"injected-queue-b2","injected-b2");
            }

            var maliciousPackage=await CompressAsync(tamperedPath);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>
                new BranchCloudSnapshotService(target).ApplySnapshotPackageAsync("B1",maliciousPackage));

            await using var check=await target.OpenAsync();
            Assert.Equal(1L,await ScalarAsync(check,"SELECT COUNT(*) FROM MedicalDocuments;"));
            Assert.Equal(1L,await ScalarAsync(check,"SELECT COUNT(*) FROM MedicalDocuments WHERE DocumentID='target-existing';"));
        }
        finally
        {
            DeleteDb(sourcePath);
            DeleteDb(targetPath);
            DeleteDb(tamperedPath);
        }
    }

    private static async Task SeedDocumentAsync(Database db,string id,string branch)
    {
        await using var c=await db.OpenAsync();
        await InsertDocumentAsync(c,id,branch);
    }

    private static async Task InsertDocumentAsync(SqliteConnection c,string id,string branch)
    {
        var cmd=c.CreateCommand();
        cmd.CommandText="""
            INSERT INTO MedicalDocuments(
                DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,
                MimeType,FileSize,SHA256,UploadedAt,UploadedBy,SyncStatus)
            VALUES($id,$branch,'MEM-100','Prescription','test.pdf','/local/test.pdf',
                'application/pdf',12,'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',
                '2026-12-05T00:00:00Z','test-user','Pending');
            """;
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$branch",branch);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SeedQueueAsync(Database db,string queueId,string documentId)
    {
        await using var c=await db.OpenAsync();
        await InsertQueueAsync(c,queueId,documentId);
    }

    private static async Task InsertQueueAsync(SqliteConnection c,string queueId,string documentId)
    {
        var cmd=c.CreateCommand();
        cmd.CommandText="""
            INSERT INTO MedicalDocumentSyncQueue(QueueID,DocumentID,Operation,Status,CreatedAt)
            VALUES($queue,$document,'Upload','Pending','2026-12-05T00:00:00Z');
            """;
        cmd.Parameters.AddWithValue("$queue",queueId);
        cmd.Parameters.AddWithValue("$document",documentId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SeedCloudStateAsync(Database db,string branch)
    {
        await using var c=await db.OpenAsync();
        var cmd=c.CreateCommand();
        cmd.CommandText="""
            INSERT INTO BranchCloudSnapshotState(Branch,BaseCloudVersion,LastLocalHash,UpdatedAt)
            VALUES($branch,'v1','hash','2026-12-05T00:00:00Z');
            """;
        cmd.Parameters.AddWithValue("$branch",branch);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection c,string sql)
    {
        var cmd=c.CreateCommand();
        cmd.CommandText=sql;
        var value=await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(value);
    }

    private static async Task DecompressAsync(byte[] package,string destinationPath)
    {
        await using var input=new MemoryStream(package);
        await using var gzip=new GZipStream(input,CompressionMode.Decompress);
        await using var output=new FileStream(destinationPath,FileMode.Create,FileAccess.Write,FileShare.None);
        await gzip.CopyToAsync(output);
    }

    private static async Task<byte[]> CompressAsync(string databasePath)
    {
        await using var input=new FileStream(databasePath,FileMode.Open,FileAccess.Read,FileShare.Read);
        await using var output=new MemoryStream();
        await using(var gzip=new GZipStream(output,CompressionLevel.Optimal,true))
            await input.CopyToAsync(gzip);
        return output.ToArray();
    }

    private static string TempDb()=>Path.Combine(Path.GetTempPath(),$"snapshot-isolation-{Guid.NewGuid():N}.db");

    private static void DeleteDb(string path)
    {
        foreach(var file in new[]{path,path+"-wal",path+"-shm"})
            try{if(File.Exists(file))File.Delete(file);}catch{}
    }
}
