using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed class ReferenceCodeRepository(Database db)
{
    public async Task<HashSet<string>> GetMasterCodesAsync(CancellationToken ct = default) =>
        await ReadCodesAsync("MasterCodes", ct);

    public async Task<HashSet<string>> GetMilkCodesAsync(CancellationToken ct = default) =>
        await ReadCodesAsync("MilkCodes", ct);

    private async Task<HashSet<string>> ReadCodesAsync(string table, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT Code FROM {table}";
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var code = CodeNormalizer.Normalize(reader.GetString(0));
            if (code.Length > 0) result.Add(code);
        }
        return result;
    }

    public Task<int> UpsertMasterCodesAsync(IEnumerable<(string Code, string? Description)> codes, CancellationToken ct = default) =>
        UpsertAsync("MasterCodes", codes, ct);

    public Task<int> UpsertMilkCodesAsync(IEnumerable<(string Code, string? Description)> codes, CancellationToken ct = default) =>
        UpsertAsync("MilkCodes", codes, ct);

    private async Task<int> UpsertAsync(string table, IEnumerable<(string Code, string? Description)> codes, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var count = 0;
        foreach (var item in codes)
        {
            var code = CodeNormalizer.Normalize(item.Code);
            if (code.Length == 0) continue;
            var cmd = c.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = $"""
                INSERT INTO {table}(Code, Description, UpdatedAt) VALUES($code,$description,$now)
                ON CONFLICT(Code) DO UPDATE SET Description=excluded.Description, UpdatedAt=excluded.UpdatedAt;
                """;
            cmd.Parameters.AddWithValue("$code", code);
            cmd.Parameters.AddWithValue("$description", (object?)item.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            count += await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return count;
    }
}