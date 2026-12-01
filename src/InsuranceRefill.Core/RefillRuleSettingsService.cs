using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed class RefillRuleSettingsService(Database database)
{
    public async Task<RefillRuleSettings> GetCurrentAsync(CancellationToken ct=default)
    {
        await using var c=await database.OpenAsync(ct);
        var q=c.CreateCommand();
        q.CommandText="SELECT MilkQuantityThreshold,MilkThresholdDays,MilkMultiplier,NonMilkLowMaximum,NonMilkMidMaximum,NonMilkLowDays,NonMilkMidDays,NonMilkHighDays FROM RefillRuleSettings WHERE Id=1;";
        await using var rd=await q.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct))return RefillRuleSettings.Default;
        return new RefillRuleSettings(
            Convert.ToDecimal(rd.GetDouble(0)),rd.GetInt32(1),Convert.ToDecimal(rd.GetDouble(2)),
            Convert.ToDecimal(rd.GetDouble(3)),Convert.ToDecimal(rd.GetDouble(4)),
            rd.GetInt32(5),rd.GetInt32(6),rd.GetInt32(7));
    }

    public async Task SaveAsync(RefillRuleSettings settings,string updatedBy,CancellationToken ct=default)
    {
        Validate(settings);
        await using var c=await database.OpenAsync(ct);
        await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
        var q=c.CreateCommand();q.Transaction=tx;
        q.CommandText="""
            UPDATE RefillRuleSettings SET MilkQuantityThreshold=$milkThreshold,MilkThresholdDays=$milkDays,
             MilkMultiplier=$milkMultiplier,NonMilkLowMaximum=$lowMaximum,NonMilkMidMaximum=$midMaximum,
             NonMilkLowDays=$lowDays,NonMilkMidDays=$midDays,NonMilkHighDays=$highDays,
             UpdatedAt=$updatedAt,UpdatedBy=$updatedBy WHERE Id=1;
            """;
        q.Parameters.AddWithValue("$milkThreshold",(double)settings.MilkQuantityThreshold);
        q.Parameters.AddWithValue("$milkDays",settings.MilkThresholdDays);
        q.Parameters.AddWithValue("$milkMultiplier",(double)settings.MilkMultiplier);
        q.Parameters.AddWithValue("$lowMaximum",(double)settings.NonMilkLowMaximum);
        q.Parameters.AddWithValue("$midMaximum",(double)settings.NonMilkMidMaximum);
        q.Parameters.AddWithValue("$lowDays",settings.NonMilkLowDays);
        q.Parameters.AddWithValue("$midDays",settings.NonMilkMidDays);
        q.Parameters.AddWithValue("$highDays",settings.NonMilkHighDays);
        q.Parameters.AddWithValue("$updatedAt",DateTimeOffset.UtcNow.ToString("O"));
        q.Parameters.AddWithValue("$updatedBy",updatedBy);
        await q.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public static void Validate(RefillRuleSettings x)
    {
        if(x.MilkQuantityThreshold<=0||x.MilkMultiplier<=0)
            throw new InvalidOperationException("Milk quantity threshold and multiplier must be greater than zero.");
        if(x.NonMilkLowMaximum<0||x.NonMilkMidMaximum<=x.NonMilkLowMaximum)
            throw new InvalidOperationException("Non-milk average quantity thresholds must be positive and increasing.");
        if(new[]{x.MilkThresholdDays,x.NonMilkLowDays,x.NonMilkMidDays,x.NonMilkHighDays}.Any(d=>d<1||d>3650))
            throw new InvalidOperationException("Due-date intervals must be between 1 and 3650 days.");
    }
}
