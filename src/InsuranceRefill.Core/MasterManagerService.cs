using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed class MasterManagerService(Database database)
{
    public async Task<IReadOnlyList<MasterCode>> GetCurrentAsync(CancellationToken ct = default)
    {
        await using var connection = await database.OpenAsync(ct);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT Code, Description FROM MasterCodes ORDER BY Code;";
        var result = new List<MasterCode>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new MasterCode(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return result;
    }

    public async Task<MasterDiff> CompareAsync(IEnumerable<MasterCode> incoming, CancellationToken ct = default)
    {
        var oldCodes = await GetCurrentAsync(ct);
        // Normalize legacy rows before comparison. Older databases may contain
        // values that differ only by casing or whitespace even though new imports do not.
        var oldMap = oldCodes
            .Select(x => x with { Code = CodeNormalizer.Normalize(x.Code) })
            .Where(x => x.Code.Length > 0)
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);
        var newMap = incoming
            .Select(x => x with { Code = CodeNormalizer.Normalize(x.Code) })
            .Where(x => x.Code.Length > 0)
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);

        return new MasterDiff(
            newMap.Where(x => !oldMap.ContainsKey(x.Key)).Select(x => x.Value).ToList(),
            oldMap.Where(x => !newMap.ContainsKey(x.Key)).Select(x => x.Value).ToList(),
            newMap.Where(x => oldMap.ContainsKey(x.Key)).Select(x => x.Value).ToList());
    }

    public async Task<MasterRefreshResult> CommitAsync(IEnumerable<MasterCode> incoming, string sourceFile, CancellationToken ct = default)
    {
        var normalized = incoming
            .Select(x => x with { Code = CodeNormalizer.Normalize(x.Code) })
            .Where(x => x.Code.Length > 0)
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
            throw new InvalidOperationException("Cannot replace Master with an empty code list.");

        var diff = await CompareAsync(normalized, ct);
        var refreshedAt = DateTimeOffset.UtcNow;

        await using var connection = await database.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        try
        {
            var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM MasterCodes;";
            await delete.ExecuteNonQueryAsync(ct);

            foreach (var item in normalized)
            {
                var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO MasterCodes(Code, Description, UpdatedAt)
                    VALUES($code, $description, $updatedAt);
                    """;
                insert.Parameters.AddWithValue("$code", item.Code);
                insert.Parameters.AddWithValue("$description", (object?)item.Description ?? DBNull.Value);
                insert.Parameters.AddWithValue("$updatedAt", refreshedAt.ToString("O"));
                await insert.ExecuteNonQueryAsync(ct);
            }

            var history = connection.CreateCommand();
            history.Transaction = transaction;
            history.CommandText = """
                INSERT INTO MasterRefreshRuns(RefreshedAt, SourceFile, AddedCount, RemovedCount, TotalCodes)
                VALUES($at, $source, $added, $removed, $total);
                """;
            history.Parameters.AddWithValue("$at", refreshedAt.ToString("O"));
            history.Parameters.AddWithValue("$source", Path.GetFileName(sourceFile));
            history.Parameters.AddWithValue("$added", diff.AddedCount);
            history.Parameters.AddWithValue("$removed", diff.RemovedCount);
            history.Parameters.AddWithValue("$total", normalized.Count);
            await history.ExecuteNonQueryAsync(ct);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }

        return new MasterRefreshResult(diff.AddedCount, diff.RemovedCount, normalized.Count, refreshedAt);
    }
}
