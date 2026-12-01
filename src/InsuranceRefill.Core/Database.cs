using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed class Database
{
    private readonly string _connectionString;
    public Database(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = """
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS MasterCodes(Code TEXT PRIMARY KEY, Description TEXT NULL, UpdatedAt TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS MilkCodes(Code TEXT PRIMARY KEY, Description TEXT NULL, UpdatedAt TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS PurchaseLines(
          PurchaseLineKey TEXT PRIMARY KEY, MembershipId TEXT NOT NULL, FullTrxTime TEXT NOT NULL,
          Branch TEXT NOT NULL, ItemCode TEXT NOT NULL, Quantity REAL NOT NULL, PayloadJson TEXT NOT NULL,
          UpdatedAt TEXT NOT NULL DEFAULT '', AutoStatus TEXT NOT NULL DEFAULT 'Incomplete'
        );
        CREATE TABLE IF NOT EXISTS ImportRuns(
          Id INTEGER PRIMARY KEY AUTOINCREMENT, StartedAt TEXT NOT NULL, SourceFiles TEXT NOT NULL,
          AcceptedRows INTEGER NOT NULL, RejectedRows INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS MasterRefreshRuns(
          Id INTEGER PRIMARY KEY AUTOINCREMENT, RefreshedAt TEXT NOT NULL, SourceFile TEXT NOT NULL,
          AddedCount INTEGER NOT NULL, RemovedCount INTEGER NOT NULL, TotalCodes INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS MilkRefreshRuns(
          Id INTEGER PRIMARY KEY AUTOINCREMENT, RefreshedAt TEXT NOT NULL, SourceFile TEXT NOT NULL,
          TotalCodes INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS FollowUp(
          FollowUpKey TEXT PRIMARY KEY, Branch TEXT NOT NULL, LoyaltyPhone TEXT NOT NULL,
          MembershipId TEXT NOT NULL, TrxDate TEXT NOT NULL, TrxTime TEXT NOT NULL,
          LoyaltyName TEXT NOT NULL DEFAULT '', Action TEXT NULL, Notes TEXT NULL,
          AutoStatus TEXT NULL, ModifiedStatus TEXT NULL, ModifiedDueDate TEXT NULL,
          Updated TEXT NULL, UpdatedBy TEXT NULL
        );
        """;
        await cmd.ExecuteNonQueryAsync(ct);
        await EnsureColumnAsync(c, "PurchaseLines", "UpdatedAt", "TEXT NOT NULL DEFAULT ''", ct);
        await EnsureColumnAsync(c, "PurchaseLines", "AutoStatus", "TEXT NOT NULL DEFAULT 'Incomplete'", ct);
    }

    private static async Task EnsureColumnAsync(SqliteConnection c, string table, string column, string definition, CancellationToken ct)
    {
        var check=c.CreateCommand(); check.CommandText=$"PRAGMA table_info({table});";
        await using var reader=await check.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            if(string.Equals(reader.GetString(1),column,StringComparison.OrdinalIgnoreCase)) return;
        await reader.DisposeAsync();
        var alter=c.CreateCommand(); alter.CommandText=$"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync(ct);
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct);
        return c;
    }
}
