using Microsoft.Data.Sqlite;
namespace InsuranceRefill.Core;
public sealed class Database
{
 private readonly string _connectionString;
 private readonly string _databasePath;
 public string DatabasePath=>_databasePath;
 public Database(string databasePath){_databasePath=Path.GetFullPath(databasePath);Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);_connectionString=new SqliteConnectionStringBuilder{DataSource=_databasePath,ForeignKeys=true}.ToString();}
 public async Task InitializeAsync(CancellationToken ct=default)
 {
  await using var c=new SqliteConnection(_connectionString);await c.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="""
  PRAGMA journal_mode=WAL;
  CREATE TABLE IF NOT EXISTS Users(
   UserId TEXT PRIMARY KEY,PasswordHash TEXT NOT NULL,PasswordSalt TEXT NOT NULL,Role TEXT NOT NULL,
   Approval TEXT NOT NULL,Branch TEXT NOT NULL DEFAULT '',Contact TEXT NOT NULL DEFAULT '',
   CreatedAt TEXT NOT NULL,UpdatedAt TEXT NOT NULL);
  CREATE TABLE IF NOT EXISTS MasterCodes(Code TEXT PRIMARY KEY,Description TEXT NULL,UpdatedAt TEXT NOT NULL);
  CREATE TABLE IF NOT EXISTS MilkCodes(Code TEXT PRIMARY KEY,Description TEXT NULL,UpdatedAt TEXT NOT NULL);
  CREATE TABLE IF NOT EXISTS PurchaseLines(
   PurchaseLineKey TEXT PRIMARY KEY,InvoiceKey TEXT NOT NULL DEFAULT '',MembershipId TEXT NOT NULL,FullTrxTime TEXT NOT NULL,
   Branch TEXT NOT NULL,ItemCode TEXT NOT NULL,Description TEXT NOT NULL DEFAULT '',NphiesPayerCode TEXT NOT NULL DEFAULT '',Quantity REAL NOT NULL,
   PreNetValue REAL NOT NULL DEFAULT 0,ReceiptNumber TEXT NOT NULL DEFAULT '',TrxMonth TEXT NOT NULL DEFAULT '',
   TrxDate TEXT NOT NULL DEFAULT '',TrxTime TEXT NOT NULL DEFAULT '',LoyaltyName TEXT NOT NULL DEFAULT '',
   LoyaltyPhone TEXT NOT NULL DEFAULT '',SourceFile TEXT NOT NULL DEFAULT '',IsMilk INTEGER NOT NULL DEFAULT 0,
   AverageQuantity REAL NOT NULL DEFAULT 0,NetValueSum REAL NOT NULL DEFAULT 0,CalculatedDueDate TEXT NOT NULL DEFAULT '',
   PayloadJson TEXT NOT NULL DEFAULT '{}',UpdatedAt TEXT NOT NULL DEFAULT '',AutoStatus TEXT NOT NULL DEFAULT 'Incomplete');
  CREATE TABLE IF NOT EXISTS PurchaseLineOverrides(PurchaseLineKey TEXT PRIMARY KEY,ModifiedStatus TEXT NULL,ModifiedDueDate TEXT NULL,UpdatedAt TEXT NULL,UpdatedBy TEXT NULL);
  CREATE TABLE IF NOT EXISTS ImportRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,StartedAt TEXT NOT NULL,SourceFiles TEXT NOT NULL,AcceptedRows INTEGER NOT NULL,RejectedRows INTEGER NOT NULL,InsertedRows INTEGER NOT NULL DEFAULT 0,UpdatedRows INTEGER NOT NULL DEFAULT 0,DuplicateRowsMerged INTEGER NOT NULL DEFAULT 0,MilkRowsOmitted INTEGER NOT NULL DEFAULT 0);
  CREATE TABLE IF NOT EXISTS MasterRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT NOT NULL,SourceFile TEXT NOT NULL,AddedCount INTEGER NOT NULL,RemovedCount INTEGER NOT NULL,TotalCodes INTEGER NOT NULL);
  CREATE TABLE IF NOT EXISTS MilkRefreshRuns(Id INTEGER PRIMARY KEY AUTOINCREMENT,RefreshedAt TEXT NOT NULL,SourceFile TEXT NOT NULL,TotalCodes INTEGER NOT NULL);
  CREATE TABLE IF NOT EXISTS FollowUp(
   FollowUpKey TEXT PRIMARY KEY,InvoiceKey TEXT NOT NULL DEFAULT '',Branch TEXT NOT NULL DEFAULT '',LoyaltyPhone TEXT NOT NULL DEFAULT '',
   MembershipId TEXT NOT NULL DEFAULT '',TrxDate TEXT NOT NULL DEFAULT '',TrxTime TEXT NOT NULL DEFAULT '',LoyaltyName TEXT NOT NULL DEFAULT '',
   Action TEXT NULL,Notes TEXT NULL,AutoStatus TEXT NULL,ModifiedStatus TEXT NULL,ModifiedDueDate TEXT NULL,Updated TEXT NULL,UpdatedBy TEXT NULL);
  CREATE TABLE IF NOT EXISTS LegacyFollowUpRows(
   LegacyRowKey TEXT PRIMARY KEY,SourceFile TEXT NOT NULL,SourceRowNumber INTEGER NOT NULL,Branch TEXT NOT NULL DEFAULT '',
   LoyaltyPhone TEXT NOT NULL DEFAULT '',DueDate TEXT NOT NULL DEFAULT '',TrxDate TEXT NOT NULL DEFAULT '',TrxTime TEXT NOT NULL DEFAULT '',
   LoyaltyName TEXT NOT NULL DEFAULT '',MembershipId TEXT NOT NULL DEFAULT '',Action TEXT NOT NULL DEFAULT '',Notes TEXT NOT NULL DEFAULT '',
   Updated TEXT NOT NULL DEFAULT '',UpdatedBy TEXT NOT NULL DEFAULT '',OriginalStatus TEXT NOT NULL DEFAULT '',
   StatusUpdated TEXT NOT NULL DEFAULT '',ModifiedDueDate TEXT NOT NULL DEFAULT '',ModifiedDate TEXT NOT NULL DEFAULT '',
   ItemCode TEXT NOT NULL DEFAULT '',ImportedAt TEXT NOT NULL,Matched INTEGER NOT NULL DEFAULT 0,MatchReason TEXT NOT NULL DEFAULT '');
  CREATE TABLE IF NOT EXISTS LegacyMigrationRuns(
   Id INTEGER PRIMARY KEY AUTOINCREMENT,ImportedAt TEXT NOT NULL,SourceFile TEXT NOT NULL,
   TotalRows INTEGER NOT NULL,MatchedRows INTEGER NOT NULL,UnmatchedRows INTEGER NOT NULL);
  CREATE TABLE IF NOT EXISTS SavedPrescriptions(
   Id TEXT PRIMARY KEY,InvoiceKey TEXT NOT NULL,MembershipId TEXT NOT NULL DEFAULT '',Branch TEXT NOT NULL DEFAULT '',
   LoyaltyPhone TEXT NOT NULL DEFAULT '',LoyaltyName TEXT NOT NULL DEFAULT '',DueDate TEXT NOT NULL DEFAULT '',
   CreatedAt TEXT NOT NULL,CreatedBy TEXT NOT NULL DEFAULT '');
  CREATE INDEX IF NOT EXISTS IX_SavedPrescriptions_Member ON SavedPrescriptions(MembershipId,LoyaltyPhone);
  CREATE TABLE IF NOT EXISTS SavedPrescriptionLines(
   Id INTEGER PRIMARY KEY AUTOINCREMENT,PrescriptionId TEXT NOT NULL,ItemCode TEXT NOT NULL,Description TEXT NOT NULL DEFAULT '',
   Quantity REAL NOT NULL DEFAULT 0,PreNetValue REAL NOT NULL DEFAULT 0,
   FOREIGN KEY(PrescriptionId) REFERENCES SavedPrescriptions(Id) ON DELETE CASCADE);
  CREATE TABLE IF NOT EXISTS CentralReferenceState(
   Id INTEGER PRIMARY KEY CHECK(Id=1),Version TEXT NOT NULL DEFAULT '',PublishedAt TEXT NOT NULL DEFAULT '');
  INSERT OR IGNORE INTO CentralReferenceState(Id,Version,PublishedAt) VALUES(1,'','');
  CREATE TABLE IF NOT EXISTS BranchDriveBackupState(
   Branch TEXT PRIMARY KEY,GoogleEmail TEXT NOT NULL,DriveFolderId TEXT NOT NULL,
   LastSuccessfulBackupUtc TEXT NOT NULL DEFAULT '',LastSha256 TEXT NOT NULL DEFAULT '',
   LastDriveFileId TEXT NOT NULL DEFAULT '',UpdatedAt TEXT NOT NULL);
  CREATE TABLE IF NOT EXISTS BranchCloudSnapshotState(
   Branch TEXT PRIMARY KEY,BaseCloudVersion TEXT NOT NULL DEFAULT '',LastLocalHash TEXT NOT NULL DEFAULT '',UpdatedAt TEXT NOT NULL DEFAULT '');
  CREATE TABLE IF NOT EXISTS BranchSnapshotMetadata(
   Id INTEGER PRIMARY KEY CHECK(Id=1),Branch TEXT NOT NULL,FormatVersion TEXT NOT NULL DEFAULT '1');
  """;
  await cmd.ExecuteNonQueryAsync(ct);
  string[][] columns=[
   ["PurchaseLines","InvoiceKey","TEXT NOT NULL DEFAULT ''"],["PurchaseLines","Description","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","NphiesPayerCode","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","PreNetValue","REAL NOT NULL DEFAULT 0"],["PurchaseLines","ReceiptNumber","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","TrxMonth","TEXT NOT NULL DEFAULT ''"],["PurchaseLines","TrxDate","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","TrxTime","TEXT NOT NULL DEFAULT ''"],["PurchaseLines","LoyaltyName","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","LoyaltyPhone","TEXT NOT NULL DEFAULT ''"],["PurchaseLines","SourceFile","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","IsMilk","INTEGER NOT NULL DEFAULT 0"],["PurchaseLines","AverageQuantity","REAL NOT NULL DEFAULT 0"],
   ["PurchaseLines","NetValueSum","REAL NOT NULL DEFAULT 0"],["PurchaseLines","CalculatedDueDate","TEXT NOT NULL DEFAULT ''"],
   ["PurchaseLines","UpdatedAt","TEXT NOT NULL DEFAULT ''"],["PurchaseLines","AutoStatus","TEXT NOT NULL DEFAULT 'Incomplete'"],
   ["ImportRuns","InsertedRows","INTEGER NOT NULL DEFAULT 0"],["ImportRuns","UpdatedRows","INTEGER NOT NULL DEFAULT 0"],
   ["ImportRuns","DuplicateRowsMerged","INTEGER NOT NULL DEFAULT 0"],["ImportRuns","MilkRowsOmitted","INTEGER NOT NULL DEFAULT 0"],
   ["FollowUp","InvoiceKey","TEXT NOT NULL DEFAULT ''"],["FollowUp","Branch","TEXT NOT NULL DEFAULT ''"],
   ["FollowUp","LoyaltyPhone","TEXT NOT NULL DEFAULT ''"],["FollowUp","MembershipId","TEXT NOT NULL DEFAULT ''"],
   ["FollowUp","TrxDate","TEXT NOT NULL DEFAULT ''"],["FollowUp","TrxTime","TEXT NOT NULL DEFAULT ''"],
   ["FollowUp","LoyaltyName","TEXT NOT NULL DEFAULT ''"],["FollowUp","AutoStatus","TEXT NULL"],
   ["FollowUp","ModifiedStatus","TEXT NULL"],["FollowUp","ModifiedDueDate","TEXT NULL"],["FollowUp","Updated","TEXT NULL"],["FollowUp","UpdatedBy","TEXT NULL"]];
  foreach(var col in columns)await EnsureColumnAsync(c,col[0],col[1],col[2],ct);
  var ix=c.CreateCommand();ix.CommandText="""
   CREATE INDEX IF NOT EXISTS IX_PurchaseLines_DueDate ON PurchaseLines(CalculatedDueDate);
   CREATE INDEX IF NOT EXISTS IX_PurchaseLines_InvoiceKey ON PurchaseLines(InvoiceKey);
   CREATE INDEX IF NOT EXISTS IX_PurchaseLines_Branch_TrxDate ON PurchaseLines(Branch COLLATE NOCASE,TrxDate DESC);
   CREATE INDEX IF NOT EXISTS IX_PurchaseLines_AutoLookup ON PurchaseLines(MembershipId,Branch,ItemCode,FullTrxTime);
   CREATE INDEX IF NOT EXISTS IX_FollowUp_InvoiceKey ON FollowUp(InvoiceKey);
   """;await ix.ExecuteNonQueryAsync(ct);
 }
 private static async Task EnsureColumnAsync(SqliteConnection c,string table,string column,string definition,CancellationToken ct)
 {
  var check=c.CreateCommand();check.CommandText=$"PRAGMA table_info({table});";await using var reader=await check.ExecuteReaderAsync(ct);
  while(await reader.ReadAsync(ct))if(string.Equals(reader.GetString(1),column,StringComparison.OrdinalIgnoreCase))return;
  await reader.DisposeAsync();var alter=c.CreateCommand();alter.CommandText=$"ALTER TABLE {table} ADD COLUMN {column} {definition};";await alter.ExecuteNonQueryAsync(ct);
 }
 public async Task BackupToAsync(string destinationPath,CancellationToken ct=default)
 {
  var path=Path.GetFullPath(destinationPath);
  if(string.Equals(path,_databasePath,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Backup destination must be different from the live database.");
  Directory.CreateDirectory(Path.GetDirectoryName(path)!);
  await using var source=await OpenAsync(ct);
  await using var target=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,ForeignKeys=true}.ToString());
  await target.OpenAsync(ct);
  source.BackupDatabase(target);
 }
 public async Task RestoreFromAsync(string backupPath,CancellationToken ct=default)
 {
  var path=Path.GetFullPath(backupPath);
  if(!File.Exists(path))throw new FileNotFoundException("Database backup file not found.",path);
  if(string.Equals(path,_databasePath,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The selected backup is already the live database.");
  await using var source=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly}.ToString());
  await source.OpenAsync(ct);
  await using var target=await OpenAsync(ct);
  source.BackupDatabase(target);
 }
 public async Task<SqliteConnection> OpenAsync(CancellationToken ct=default){var c=new SqliteConnection(_connectionString);await c.OpenAsync(ct);return c;}
}
