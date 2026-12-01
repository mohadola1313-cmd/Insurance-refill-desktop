using System.Text.Json.Nodes;

namespace InsuranceRefill.Core;

public sealed record CentralReferenceSnapshot(string Version,string PublishedAt,
    IReadOnlyList<MasterCode> Master,IReadOnlyList<MasterCode> Milk,RefillRuleSettings Rules);

public sealed class CentralReferenceSyncService(FirebaseRestClient firebase)
{
    private const int ChunkSize=250;
    private const string CurrentDocument="desktopPortalReference/current";

    public async Task<string> PublishAsync(IEnumerable<MasterCode> master,IEnumerable<MasterCode> milk,RefillRuleSettings rules,
        string idToken,string publishedBy,CancellationToken ct=default)
    {
        RefillRuleSettingsService.Validate(rules);
        var masterRows=Normalize(master);var milkRows=Normalize(milk);
        if(masterRows.Count==0)throw new InvalidOperationException("Cannot publish an empty Master reference.");
        if(milkRows.Count==0)throw new InvalidOperationException("Cannot publish an empty Milk reference. Load the Milk list before publishing.");
        var version=DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss")+"-"+Guid.NewGuid().ToString("N")[..8];
        var publishedAt=DateTimeOffset.UtcNow.ToString("O");
        var releasePath=$"desktopPortalReleases/{version}";

        var releaseMetadata=FirebaseRestClient.EncodeFields(new Dictionary<string,object?>
        {
            ["version"]=version,["publishedAt"]=publishedAt,["publishedBy"]=publishedBy,
            ["masterCount"]=masterRows.Count,["milkCount"]=milkRows.Count,["status"]="uploading"
        });
        AddRuleFields(releaseMetadata,rules);
        await firebase.PatchDocumentAsync(releasePath,releaseMetadata,idToken,ct);

        await WriteChunksAsync(releasePath,"masterChunks",masterRows,idToken,ct);
        await WriteChunksAsync(releasePath,"milkChunks",milkRows,idToken,ct);

        var publishedMetadata=FirebaseRestClient.EncodeFields(new Dictionary<string,object?>
        {
            ["version"]=version,["publishedAt"]=publishedAt,["publishedBy"]=publishedBy,
            ["masterCount"]=masterRows.Count,["milkCount"]=milkRows.Count,["status"]="published"
        });
        AddRuleFields(publishedMetadata,rules);
        await firebase.PatchDocumentAsync(releasePath,publishedMetadata,idToken,ct);

        // The current pointer is updated last: branch devices never see a partially uploaded release.
        await firebase.PatchDocumentAsync(CurrentDocument,FirebaseRestClient.EncodeFields(new Dictionary<string,object?>
        {
            ["version"]=version,["publishedAt"]=publishedAt,["releasePath"]=releasePath
        }),idToken,ct);
        return version;
    }

    public async Task<CentralReferenceSnapshot?> DownloadCurrentAsync(string idToken,CancellationToken ct=default)
    {
        var pointer=await firebase.GetDocumentAsync(CurrentDocument,idToken,ct);
        if(pointer is null)return null;
        var version=ReadString(pointer,"version");
        var releasePath=ReadString(pointer,"releasePath");
        if(string.IsNullOrWhiteSpace(version)||string.IsNullOrWhiteSpace(releasePath))
            throw new InvalidOperationException("Central reference pointer is incomplete.");

        var release=await firebase.GetDocumentAsync(releasePath,idToken,ct);
        if(release is null||!string.Equals(ReadString(release,"status"),"published",StringComparison.Ordinal))
            throw new InvalidOperationException("The current central reference release is not fully published.");

        var master=await ReadKindAsync(releasePath,"masterChunks",idToken,ct);
        var milk=await ReadKindAsync(releasePath,"milkChunks",idToken,ct);
        var expectedMaster=ReadInt(release,"masterCount");var expectedMilk=ReadInt(release,"milkCount");
        if(master.Count!=expectedMaster||milk.Count!=expectedMilk||master.Count==0||milk.Count==0)
            throw new InvalidOperationException("Central reference validation failed. The existing local references were not changed.");

        return new CentralReferenceSnapshot(version,ReadString(release,"publishedAt"),master,milk,ReadRules(release));
    }

    public static async Task<string> GetLocalVersionAsync(Database database,CancellationToken ct=default)
    {
        await using var c=await database.OpenAsync(ct);
        var q=c.CreateCommand();q.CommandText="SELECT Version FROM CentralReferenceState WHERE Id=1;";
        return Convert.ToString(await q.ExecuteScalarAsync(ct))??"";
    }

    public static async Task SaveLocalVersionAsync(Database database,string version,string publishedAt,CancellationToken ct=default)
    {
        await using var c=await database.OpenAsync(ct);
        var q=c.CreateCommand();q.CommandText="UPDATE CentralReferenceState SET Version=$version,PublishedAt=$publishedAt WHERE Id=1;";
        q.Parameters.AddWithValue("$version",version);q.Parameters.AddWithValue("$publishedAt",publishedAt);
        await q.ExecuteNonQueryAsync(ct);
    }

    public async Task ApplyToLocalAsync(Database database,CentralReferenceSnapshot snapshot,CancellationToken ct=default)
    {
        RefillRuleSettingsService.Validate(snapshot.Rules);
        var master=Normalize(snapshot.Master);var milk=Normalize(snapshot.Milk);
        if(master.Count==0)throw new InvalidOperationException("The downloaded Master reference is empty.");
        if(milk.Count==0)throw new InvalidOperationException("The downloaded Milk reference is empty.");
        var now=DateTimeOffset.UtcNow.ToString("O");
        await using var connection=await database.OpenAsync(ct);
        await using var transaction=await connection.BeginTransactionAsync(ct);
        try
        {
            var clear=connection.CreateCommand();clear.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            clear.CommandText="DELETE FROM MasterCodes; DELETE FROM MilkCodes;";
            await clear.ExecuteNonQueryAsync(ct);

            foreach(var item in master)
            {
                var cmd=connection.CreateCommand();cmd.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                cmd.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES($code,$description,$at);";
                cmd.Parameters.AddWithValue("$code",item.Code);cmd.Parameters.AddWithValue("$description",(object?)item.Description??DBNull.Value);
                cmd.Parameters.AddWithValue("$at",now);await cmd.ExecuteNonQueryAsync(ct);
            }
            foreach(var item in milk)
            {
                var cmd=connection.CreateCommand();cmd.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                cmd.CommandText="INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES($code,$description,$at);";
                cmd.Parameters.AddWithValue("$code",item.Code);cmd.Parameters.AddWithValue("$description",(object?)item.Description??DBNull.Value);
                cmd.Parameters.AddWithValue("$at",now);await cmd.ExecuteNonQueryAsync(ct);
            }

            var masterLog=connection.CreateCommand();masterLog.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            masterLog.CommandText="INSERT INTO MasterRefreshRuns(RefreshedAt,SourceFile,AddedCount,RemovedCount,TotalCodes) VALUES($at,$source,0,0,$count);";
            masterLog.Parameters.AddWithValue("$at",now);masterLog.Parameters.AddWithValue("$source","Central release "+snapshot.Version);
            masterLog.Parameters.AddWithValue("$count",master.Count);await masterLog.ExecuteNonQueryAsync(ct);

            var milkLog=connection.CreateCommand();milkLog.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            milkLog.CommandText="INSERT INTO MilkRefreshRuns(RefreshedAt,SourceFile,TotalCodes) VALUES($at,$source,$count);";
            milkLog.Parameters.AddWithValue("$at",now);milkLog.Parameters.AddWithValue("$source","Central release "+snapshot.Version);
            milkLog.Parameters.AddWithValue("$count",milk.Count);await milkLog.ExecuteNonQueryAsync(ct);

            var rules=snapshot.Rules;var ruleUpdate=connection.CreateCommand();
            ruleUpdate.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            ruleUpdate.CommandText="UPDATE RefillRuleSettings SET MilkQuantityThreshold=$mt,MilkThresholdDays=$md,MilkMultiplier=$mm,NonMilkLowMaximum=$lo,NonMilkMidMaximum=$hi,NonMilkLowDays=$ld,NonMilkMidDays=$hd,NonMilkHighDays=$xd,UpdatedAt=$at,UpdatedBy=$by WHERE Id=1;";
            ruleUpdate.Parameters.AddWithValue("$mt",(double)rules.MilkQuantityThreshold);ruleUpdate.Parameters.AddWithValue("$md",rules.MilkThresholdDays);
            ruleUpdate.Parameters.AddWithValue("$mm",(double)rules.MilkMultiplier);ruleUpdate.Parameters.AddWithValue("$lo",(double)rules.NonMilkLowMaximum);
            ruleUpdate.Parameters.AddWithValue("$hi",(double)rules.NonMilkMidMaximum);ruleUpdate.Parameters.AddWithValue("$ld",rules.NonMilkLowDays);
            ruleUpdate.Parameters.AddWithValue("$hd",rules.NonMilkMidDays);ruleUpdate.Parameters.AddWithValue("$xd",rules.NonMilkHighDays);
            ruleUpdate.Parameters.AddWithValue("$at",now);ruleUpdate.Parameters.AddWithValue("$by","Central release "+snapshot.Version);
            await ruleUpdate.ExecuteNonQueryAsync(ct);

            var state=connection.CreateCommand();state.Transaction=(Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            state.CommandText="UPDATE CentralReferenceState SET Version=$version,PublishedAt=$publishedAt WHERE Id=1;";
            state.Parameters.AddWithValue("$version",snapshot.Version);state.Parameters.AddWithValue("$publishedAt",snapshot.PublishedAt);
            await state.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    private static void AddRuleFields(JsonObject fields,RefillRuleSettings rules)
    {
        var encoded=FirebaseRestClient.EncodeFields(new Dictionary<string,object?>
        {
            ["milkQuantityThreshold"]=rules.MilkQuantityThreshold,["milkThresholdDays"]=rules.MilkThresholdDays,
            ["milkMultiplier"]=rules.MilkMultiplier,["nonMilkLowMaximum"]=rules.NonMilkLowMaximum,
            ["nonMilkMidMaximum"]=rules.NonMilkMidMaximum,["nonMilkLowDays"]=rules.NonMilkLowDays,
            ["nonMilkMidDays"]=rules.NonMilkMidDays,["nonMilkHighDays"]=rules.NonMilkHighDays
        });
        foreach(var pair in encoded)fields[pair.Key]=pair.Value?.DeepClone();
    }

    private static RefillRuleSettings ReadRules(JsonObject fields)
    {
        var rules=new RefillRuleSettings(
            ReadDecimal(fields,"milkQuantityThreshold",10m),ReadInt(fields,"milkThresholdDays",28),
            ReadDecimal(fields,"milkMultiplier",2.8m),ReadDecimal(fields,"nonMilkLowMaximum",1.5m),
            ReadDecimal(fields,"nonMilkMidMaximum",2.5m),ReadInt(fields,"nonMilkLowDays",28),
            ReadInt(fields,"nonMilkMidDays",56),ReadInt(fields,"nonMilkHighDays",84));
        RefillRuleSettingsService.Validate(rules);
        return rules;
    }

    private static decimal ReadDecimal(JsonObject fields,string name,decimal fallback)=>
        decimal.TryParse(fields[name]?.ToString(),System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture,out var value)?value:fallback;

    private async Task WriteChunksAsync(string releasePath,string collection,IReadOnlyList<MasterCode> rows,
        string idToken,CancellationToken ct)
    {
        for(var offset=0;offset<rows.Count;offset+=ChunkSize)
        {
            var chunk=rows.Skip(offset).Take(ChunkSize)
                .Select(x=>new JsonObject{["code"]=x.Code,["description"]=x.Description??""}).ToList();
            var fields=new JsonObject
            {
                ["chunkIndex"]=new JsonObject{["integerValue"]=(offset/ChunkSize).ToString()},
                ["items"]=FirebaseRestClient.EncodeArray(chunk)
            };
            await firebase.PatchDocumentAsync($"{releasePath}/{collection}/{offset/ChunkSize:D5}",fields,idToken,ct);
        }
    }

    private async Task<IReadOnlyList<MasterCode>> ReadKindAsync(string releasePath,string collection,
        string idToken,CancellationToken ct)
    {
        var docs=await firebase.ReadChunkItemsAsync($"{releasePath}/{collection}",idToken,ct);
        return docs.Select(x=>new MasterCode(
                CodeNormalizer.Normalize(x["code"]?.GetValue<string>()??""),
                x["description"]?.GetValue<string>()))
            .Where(x=>x.Code.Length>0)
            .OrderBy(x=>x.Code,StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<MasterCode> Normalize(IEnumerable<MasterCode> rows)=>rows
        .Select(x=>x with{Code=CodeNormalizer.Normalize(x.Code)})
        .Where(x=>x.Code.Length>0)
        .GroupBy(x=>x.Code,StringComparer.OrdinalIgnoreCase).Select(g=>g.First())
        .OrderBy(x=>x.Code,StringComparer.OrdinalIgnoreCase).ToList();

    private static string ReadString(JsonObject fields,string name)=>fields[name]?.GetValue<string>()??"";
    private static int ReadInt(JsonObject fields,string name,int fallback=0)=>int.TryParse(fields[name]?.ToString(),out var value)?value:fallback;
}
