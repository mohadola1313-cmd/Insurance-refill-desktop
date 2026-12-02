using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed class MilkManagerService(Database database)
{
    public async Task<IReadOnlyList<MasterCode>> GetCurrentAsync(CancellationToken ct=default)
    {
        await using var c=await database.OpenAsync(ct);
        var cmd=c.CreateCommand();cmd.CommandText="SELECT Code,Description FROM MilkCodes ORDER BY Code;";
        var rows=new List<MasterCode>();await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct))rows.Add(new MasterCode(rd.GetString(0),rd.IsDBNull(1)?null:rd.GetString(1)));
        return rows;
    }

    public async Task<int> GetCountAsync(CancellationToken ct=default)
    {
        await using var c=await database.OpenAsync(ct);
        var cmd=c.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM MilkCodes;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task<int> ReplaceAsync(IEnumerable<MasterCode> incoming,string sourceFile,CancellationToken ct=default,bool allowEmpty=false,bool preserveExisting=false)
    {
        var codes=incoming.Select(x=>x with { Code=CodeNormalizer.Normalize(x.Code) })
            .Where(x=>x.Code.Length>0).GroupBy(x=>x.Code,StringComparer.OrdinalIgnoreCase)
            .Select(g=>g.First()).ToList();
        if(codes.Count==0&&!allowEmpty) throw new InvalidOperationException("Cannot replace Milk list with an empty code list.");
        var now=DateTimeOffset.UtcNow.ToString("O");
        await using var c=await database.OpenAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);

        if(preserveExisting)
        {
            var existing=c.CreateCommand();existing.Transaction=(SqliteTransaction)tx;existing.CommandText="SELECT Code,Description FROM MilkCodes;";
            await using var rd=await existing.ExecuteReaderAsync(ct);
            var merged=new Dictionary<string,MasterCode>(StringComparer.OrdinalIgnoreCase);
            while(await rd.ReadAsync(ct))
            {
                var code=CodeNormalizer.Normalize(rd.GetString(0));
                if(code.Length>0)merged[code]=new MasterCode(code,rd.IsDBNull(1)?null:rd.GetString(1));
            }
            await rd.DisposeAsync();
            foreach(var item in codes)merged[item.Code]=item;
            codes=merged.Values.OrderBy(x=>x.Code,StringComparer.OrdinalIgnoreCase).ToList();
        }

        var delete=c.CreateCommand();delete.Transaction=(SqliteTransaction)tx;delete.CommandText="DELETE FROM MilkCodes;";
        await delete.ExecuteNonQueryAsync(ct);
        foreach(var item in codes)
        {
            var cmd=c.CreateCommand();cmd.Transaction=(SqliteTransaction)tx;
            cmd.CommandText="INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES($code,$description,$at);";
            cmd.Parameters.AddWithValue("$code",item.Code);
            cmd.Parameters.AddWithValue("$description",(object?)item.Description??DBNull.Value);
            cmd.Parameters.AddWithValue("$at",now);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var log=c.CreateCommand();log.Transaction=(SqliteTransaction)tx;
        log.CommandText="INSERT INTO MilkRefreshRuns(RefreshedAt,SourceFile,TotalCodes) VALUES($at,$file,$count);";
        log.Parameters.AddWithValue("$at",now);log.Parameters.AddWithValue("$file",Path.GetFileName(sourceFile));
        log.Parameters.AddWithValue("$count",codes.Count);
        await log.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return codes.Count;
    }
}
