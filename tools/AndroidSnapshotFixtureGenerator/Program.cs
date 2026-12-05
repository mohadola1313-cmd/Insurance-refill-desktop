using InsuranceRefill.Core;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.IO.Compression;

var outputPath = args.Length > 0
    ? Path.GetFullPath(args[0])
    : throw new ArgumentException("Output .gz path is required.");
var includeMedicalLeak = args.Contains("--include-medical-leak", StringComparer.OrdinalIgnoreCase);
var includeMedicalClean = args.Contains("--include-medical-clean", StringComparer.OrdinalIgnoreCase);
const string branch = "P0661";

var root = Path.Combine(Path.GetTempPath(), "InsuranceRefill-AndroidFixture-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var database = new Database(Path.Combine(root, "desktop-fixture.db"));

try
{
    await database.InitializeAsync();
    await using (var connection = await database.OpenAsync())
    await using (var transaction = connection.BeginTransaction())
    {
        await ExecuteAsync(connection, transaction, """
            INSERT INTO PurchaseLines(
                PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,
                Description,Quantity,CalculatedDueDate,AutoStatus
            ) VALUES(
                'fixture-line-001','fixture-invoice-001','fixture-member-001',
                '2026-12-01T10:30:00','P0661','FIXTURE-ITEM-001',
                'Synthetic fixture item',2,'2026-12-29','Incomplete'
            );
            """);

        await ExecuteAsync(connection, transaction, """
            INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy)
            VALUES('fixture-line-001','Complete',NULL,'2026-12-01T10:31:00Z','fixture-user');
            """);

        await ExecuteAsync(connection, transaction, """
            INSERT INTO FollowUp(
                FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,
                LoyaltyName,Action,Notes,AutoStatus,ModifiedStatus,ModifiedDueDate,Updated,UpdatedBy
            ) VALUES(
                'fixture-followup-001','fixture-invoice-001','P0661','0000000000',
                'fixture-member-001','2026-12-01','10:30:00','Synthetic Customer',
                'Not contacted','Synthetic test record','Incomplete',NULL,NULL,
                '2026-12-01T10:31:00Z','fixture-user'
            );
            """);

        await ExecuteAsync(connection, transaction, """
            INSERT INTO LegacyFollowUpRows(
                LegacyRowKey,SourceFile,SourceRowNumber,Branch,LoyaltyPhone,DueDate,TrxDate,TrxTime,
                LoyaltyName,MembershipId,Action,Notes,Updated,UpdatedBy,OriginalStatus,StatusUpdated,
                ModifiedDueDate,ModifiedDate,ItemCode,ImportedAt,Matched,MatchReason
            ) VALUES(
                'fixture-legacy-001','synthetic.xlsx',2,'P0661','0000000000','2026-12-29',
                '2026-12-01','10:30:00','Synthetic Customer','fixture-member-001',
                'Not contacted','Synthetic legacy row','','','Incomplete','','','','FIXTURE-ITEM-001',
                '2026-12-01T10:32:00Z',1,'fixture'
            );
            """);

        await ExecuteAsync(connection, transaction, """
            INSERT INTO SavedPrescriptions(
                Id,InvoiceKey,MembershipId,Branch,LoyaltyPhone,LoyaltyName,DueDate,CreatedAt,CreatedBy
            ) VALUES(
                'fixture-prescription-001','fixture-invoice-001','fixture-member-001','P0661',
                '0000000000','Synthetic Customer','2026-12-29','2026-12-01T10:33:00Z','fixture-user'
            );
            """);

        await ExecuteAsync(connection, transaction, """
            INSERT INTO SavedPrescriptionLines(PrescriptionId,ItemCode,Description,Quantity,PreNetValue)
            VALUES('fixture-prescription-001','FIXTURE-ITEM-001','Synthetic fixture item',2,0);
            """);

        await transaction.CommitAsync();
    }

    if (includeMedicalLeak || includeMedicalClean)
    {
        var medicalDocuments = new MedicalDocumentsService(database);
        await medicalDocuments.InitializeAsync();
        await using var connection = await database.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        var medicalRows = includeMedicalLeak
            ? new[]
            {
                (Id: "11111111111141118111111111111111", Branch: "P0661"),
                (Id: "22222222222242228222222222222222", Branch: "P0806")
            }
            : new[]
            {
                (Id: "11111111111141118111111111111111", Branch: "P0661")
            };
        foreach (var item in medicalRows)
        {
            await using var document = connection.CreateCommand();
            document.Transaction = transaction;
            document.CommandText = """
                INSERT INTO MedicalDocuments(
                    DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,
                    MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus
                ) VALUES($id,$branch,'fixture-member','Other','synthetic.pdf','/synthetic/fixture.pdf',
                    'application/pdf',10,'synthetic-hash','2026-12-01T10:00:00Z','fixture',NULL,'Pending');
                """;
            document.Parameters.AddWithValue("$id", item.Id);
            document.Parameters.AddWithValue("$branch", item.Branch);
            await document.ExecuteNonQueryAsync();

            await using var queue = connection.CreateCommand();
            queue.Transaction = transaction;
            queue.CommandText = """
                INSERT INTO MedicalDocumentSyncQueue(QueueID,DocumentID,Operation,CreatedAt)
                VALUES($queue,$id,'Upload','2026-12-01T10:00:00Z');
                """;
            queue.Parameters.AddWithValue("$queue", "queue-" + item.Id);
            queue.Parameters.AddWithValue("$id", item.Id);
            await queue.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    var snapshotService = new BranchCloudSnapshotService(database);
    var package = await snapshotService.CreateSnapshotPackageAsync(branch);
    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

    if (includeMedicalLeak)
    {
        // Preserve the clean Desktop-generated package before creating the tampered copy.
        var cleanMedicalOutputPath = Path.Combine(Path.GetDirectoryName(outputPath)!, "medical-clean.db.gz");
        await File.WriteAllBytesAsync(cleanMedicalOutputPath, package.Data);
        await File.WriteAllTextAsync(
            cleanMedicalOutputPath + ".sha256",
            package.Sha256 + "  " + Path.GetFileName(cleanMedicalOutputPath) + Environment.NewLine);

        // The Desktop snapshot service must sanitize the foreign-branch rows.
        // Re-introduce a synthetic foreign-branch document only after sanitization
        // so Android receives a deliberately tampered package for rejection tests.
        var tamperedDatabasePath = Path.Combine(root, "tampered-medical-leak.db");
        await using (var compressedInput = new MemoryStream(package.Data))
        await using (var gzipInput = new GZipStream(compressedInput, CompressionMode.Decompress))
        await using (var databaseOutput = new FileStream(tamperedDatabasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await gzipInput.CopyToAsync(databaseOutput);

        await using (var tamperedConnection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = tamperedDatabasePath, ForeignKeys = true }.ToString()))
        {
            await tamperedConnection.OpenAsync();

            // Verify the real Desktop sanitizer did not leave any foreign medical row.
            await using (var verifySanitization = tamperedConnection.CreateCommand())
            {
                verifySanitization.CommandText = "SELECT DocumentID, '[' || Branch || ']' FROM MedicalDocuments;";
                await using var rows = await verifySanitization.ExecuteReaderAsync();
                while (await rows.ReadAsync())
                    Console.WriteLine($"Sanitized medical row: {rows.GetString(0)} Branch={rows.GetString(1)}");
            }
            await using (var verifySanitization = tamperedConnection.CreateCommand())
            {
                verifySanitization.CommandText =
                    "SELECT COUNT(*) FROM MedicalDocuments WHERE UPPER(TRIM(COALESCE(Branch,''))) <> UPPER(TRIM('P0661'));";
                var foreignRows = Convert.ToInt64(await verifySanitization.ExecuteScalarAsync());
                if (foreignRows != 0)
                    throw new InvalidOperationException(
                        $"Desktop snapshot sanitizer leaked {foreignRows} foreign medical document rows.");
            }

            await using var tamper = tamperedConnection.CreateCommand();
            tamper.CommandText = """
                INSERT INTO MedicalDocuments(
                    DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,
                    MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus
                ) VALUES(
                    '33333333333343338333333333333333','P0806','fixture-member','Other',
                    'tampered.pdf','/synthetic/tampered.pdf','application/pdf',10,'tampered-hash',
                    '2026-12-01T10:00:00Z','fixture',NULL,'Pending'
                );
                INSERT INTO MedicalDocumentSyncQueue(QueueID,DocumentID,Operation,CreatedAt)
                VALUES('queue-tampered-foreign','33333333333343338333333333333333','Upload','2026-12-01T10:00:00Z');
                """;
            await tamper.ExecuteNonQueryAsync();
        }

        await using var databaseInput = new FileStream(tamperedDatabasePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var compressedOutput = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await using (var gzipOutput = new GZipStream(compressedOutput, CompressionLevel.Optimal))
            await databaseInput.CopyToAsync(gzipOutput);
    }
    else
    {
        await File.WriteAllBytesAsync(outputPath, package.Data);
    }

    var outputBytes = await File.ReadAllBytesAsync(outputPath);
    var actualHash = Convert.ToHexString(SHA256.HashData(outputBytes)).ToLowerInvariant();
    if (!includeMedicalLeak && !string.Equals(actualHash, package.Sha256, StringComparison.Ordinal))
        throw new InvalidOperationException("Generated snapshot package SHA-256 did not match the Desktop service result.");

    await File.WriteAllTextAsync(outputPath + ".sha256", actualHash + "  " + Path.GetFileName(outputPath) + Environment.NewLine);
    Console.WriteLine(includeMedicalLeak
        ? $"Deliberately tampered Desktop snapshot fixture: {outputPath}"
        : $"Desktop-generated sanitized snapshot package: {outputPath}");
    Console.WriteLine($"Branch: {branch}");
    Console.WriteLine($"Bytes: {outputBytes.LongLength}");
    Console.WriteLine($"SHA-256: {actualHash}");
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

static async Task ExecuteAsync(
    SqliteConnection connection,
    SqliteTransaction transaction,
    string sql)
{
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    await command.ExecuteNonQueryAsync();
}
