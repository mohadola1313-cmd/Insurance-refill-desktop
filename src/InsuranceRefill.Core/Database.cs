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
        CREATE TABLE IF NOT EXISTS MasterCodes(
          Code TEXT PRIMARY KEY, Description TEXT NULL, UpdatedAt TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS MilkCodes(
          Code TEXT PRIMARY KEY, Description TEXT NULL, UpdatedAt TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS PurchaseLines(
          PurchaseLineKey TEXT PRIMARY KEY, MembershipId TEXT NOT NULL, FullTrxTime TEXT NOT NULL,
          Branch TEXT NOT NULL, ItemCode TEXT NOT NULL, Quantity REAL NOT NULL, PayloadJson TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS ImportRuns(
          Id INTEGER PRIMARY KEY AUTOINCREMENT, StartedAt TEXT NOT NULL, SourceFiles TEXT NOT NULL,
          AcceptedRows INTEGER NOT NULL, RejectedRows INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS MasterRefreshRuns(
          Id INTEGER PRIMARY KEY AUTOINCREMENT, RefreshedAt TEXT NOT NULL, SourceFile TEXT NOT NULL,
          AddedCount INTEGER NOT NULL, RemovedCount INTEGER NOT NULL, TotalCodes INTEGER NOT NULL
        );
        """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct);
        return c;
    }
}
