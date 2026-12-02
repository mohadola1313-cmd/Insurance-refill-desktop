using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
namespace InsuranceRefill.Core;
public sealed class LegacyFollowUpMigrationService(Database database)
{
 public async Task<LegacyMigrationResult> ImportAsync(IEnumerable<LegacyFollowUpRow> input,string sourceFile,CancellationToken ct=default)
 {
  var rows=input.ToList();if(rows.Count==0)throw new InvalidOperationException("No legacy Follow Up rows were found.");
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var matched=0;var statuses=0;var dueDates=0;var reasons=new List<string>();var now=DateTimeOffset.UtcNow.ToString("O");
  foreach(var row in rows){var a=await ApplyRowAsync(c,tx,row,ct);if(a.Matched)matched++;if(a.Status)statuses++;if(a.Due)dueDates++;if(!a.Matched)reasons.Add($"Row {row.SourceRowNumber}: {a.Reason}");await ArchiveAsync(c,tx,row,a.Matched,a.Reason,now,ct);}
  var log=c.CreateCommand();log.Transaction=tx;log.CommandText="INSERT INTO LegacyMigrationRuns(ImportedAt,SourceFile,TotalRows,MatchedRows,UnmatchedRows) VALUES($at,$file,$total,$matched,$unmatched);";
  Add(log,"$at",now);Add(log,"$file",Path.GetFileName(sourceFile));Add(log,"$total",rows.Count);Add(log,"$matched",matched);Add(log,"$unmatched",rows.Count-matched);
  await log.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
  return new LegacyMigrationResult(rows.Count,matched,rows.Count-matched,statuses,dueDates,reasons.Distinct().Take(50).ToList());
 }
 public async Task<LegacyMigrationResult> ReconcileUnmatchedAsync(CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT SourceFile,SourceRowNumber,Branch,LoyaltyPhone,DueDate,TrxDate,TrxTime,LoyaltyName,MembershipId,Action,Notes,Updated,UpdatedBy,OriginalStatus,StatusUpdated,ModifiedDueDate,ModifiedDate,ItemCode FROM LegacyFollowUpRows WHERE Matched=0 ORDER BY rowid;";
  var rows=new List<LegacyFollowUpRow>();
  await using(var rd=await cmd.ExecuteReaderAsync(ct)){while(await rd.ReadAsync(ct)){string S(int i)=>rd.IsDBNull(i)?"":rd.GetString(i);rows.Add(new LegacyFollowUpRow(S(0),rd.GetInt32(1),S(2),S(3),S(4),S(5),S(6),S(7),S(8),S(9),S(10),S(11),S(12),S(13),S(14),S(15),S(16),S(17)));}}
  var matched=0;var statuses=0;var dues=0;var reasons=new List<string>();var now=DateTimeOffset.UtcNow.ToString("O");
  foreach(var row in rows){var a=await ApplyRowAsync(c,tx,row,ct);if(a.Matched)matched++;if(a.Status)statuses++;if(a.Due)dues++;if(!a.Matched)reasons.Add($"Row {row.SourceRowNumber}: {a.Reason}");await ArchiveAsync(c,tx,row,a.Matched,a.Reason,now,ct);}
  await tx.CommitAsync(ct);return new LegacyMigrationResult(rows.Count,matched,rows.Count-matched,statuses,dues,reasons.Distinct().Take(50).ToList());
 }
 private static async Task<(bool Matched,bool Status,bool Due,string Reason)> ApplyRowAsync(SqliteConnection c,SqliteTransaction tx,LegacyFollowUpRow r,CancellationToken ct)
 {
  if(string.IsNullOrWhiteSpace(r.Branch)||!DateOnly.TryParse(r.TrxDate,CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   return(false,false,false,"Missing branch or invalid transaction date.");
  if(!DateTime.TryParse($"{r.TrxDate} {r.TrxTime}",CultureInfo.InvariantCulture,DateTimeStyles.None,out var dt))
   return(false,false,false,"Invalid transaction time.");
  var full=dt.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);var member=r.MembershipId.Trim();
  if(member.Length==0)
  {
   var fallback=c.CreateCommand();fallback.Transaction=tx;fallback.CommandText="SELECT DISTINCT MembershipId FROM PurchaseLines WHERE Branch=$b COLLATE NOCASE AND LoyaltyPhone=$p AND TrxDate=$d AND TrxTime=$t;";
   Add(fallback,"$b",r.Branch);Add(fallback,"$p",r.LoyaltyPhone);Add(fallback,"$d",r.TrxDate);Add(fallback,"$t",r.TrxTime);
   var found=new List<string>();await using(var rd=await fallback.ExecuteReaderAsync(ct))while(await rd.ReadAsync(ct))found.Add(rd.GetString(0));
   if(found.Count!=1)return(false,false,false,"Membership ID missing or transaction is ambiguous.");member=found[0];
  }
  var invoiceKey=RefillRules.BuildInvoiceKey(member,full,r.Branch);
  var exists=c.CreateCommand();exists.Transaction=tx;exists.CommandText="SELECT 1 FROM PurchaseLines WHERE InvoiceKey=$key LIMIT 1;";Add(exists,"$key",invoiceKey);
  if(await exists.ExecuteScalarAsync(ct)is null)return(false,false,false,"No matching imported sales invoice.");
  var status=NormalizeStatus(r.Status);var due=NormalizeDate(r.ModifiedDueDate);var lineMatched=string.IsNullOrWhiteSpace(r.ItemCode);
  if(!lineMatched)
  {
   var lineKey=RefillRules.BuildPurchaseLineKey(member,full,r.Branch,CodeNormalizer.Normalize(r.ItemCode));
   var line=c.CreateCommand();line.Transaction=tx;line.CommandText="SELECT 1 FROM PurchaseLines WHERE PurchaseLineKey=$key;";Add(line,"$key",lineKey);
   lineMatched=await line.ExecuteScalarAsync(ct)is not null;
   if(lineMatched&&(status is not null||due is not null))
   {
    var ov=c.CreateCommand();ov.Transaction=tx;ov.CommandText="""
     INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,ModifiedDueDate,UpdatedAt,UpdatedBy)
     VALUES($key,$status,$due,$at,$by)
     ON CONFLICT(PurchaseLineKey) DO UPDATE SET
      ModifiedStatus=CASE WHEN excluded.ModifiedStatus IS NOT NULL AND
       (PurchaseLineOverrides.ModifiedStatus IS NULL OR excluded.UpdatedAt>=COALESCE(PurchaseLineOverrides.UpdatedAt,'')) THEN excluded.ModifiedStatus ELSE PurchaseLineOverrides.ModifiedStatus END,
      ModifiedDueDate=CASE WHEN excluded.ModifiedDueDate IS NOT NULL AND
       (PurchaseLineOverrides.ModifiedDueDate IS NULL OR excluded.UpdatedAt>=COALESCE(PurchaseLineOverrides.UpdatedAt,'')) THEN excluded.ModifiedDueDate ELSE PurchaseLineOverrides.ModifiedDueDate END,
      UpdatedAt=CASE WHEN excluded.UpdatedAt>=COALESCE(PurchaseLineOverrides.UpdatedAt,'') THEN excluded.UpdatedAt ELSE PurchaseLineOverrides.UpdatedAt END,
      UpdatedBy=CASE WHEN excluded.UpdatedAt>=COALESCE(PurchaseLineOverrides.UpdatedAt,'') THEN excluded.UpdatedBy ELSE PurchaseLineOverrides.UpdatedBy END;
     """;
    Add(ov,"$key",lineKey);Add(ov,"$status",status);Add(ov,"$due",due);
    Add(ov,"$at",First(r.StatusUpdated,r.ModifiedDate,r.Updated,DateTimeOffset.UtcNow.ToString("O")));
    Add(ov,"$by",First(r.UpdatedBy,"Legacy Migration"));await ov.ExecuteNonQueryAsync(ct);
   }
  }
  await UpsertFollowUpAsync(c,tx,invoiceKey,r,status,due,string.IsNullOrWhiteSpace(r.ItemCode),ct);
  if(!lineMatched)return(false,false,false,"Invoice exists but the item code does not match a stored purchase line.");
  return(true,status is not null,due is not null,"Matched.");
 }
 private static async Task UpsertFollowUpAsync(SqliteConnection c,SqliteTransaction tx,string key,LegacyFollowUpRow r,string? status,string? due,bool invoiceLevel,CancellationToken ct)
 {
  var q=c.CreateCommand();q.Transaction=tx;q.CommandText="""
   INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,Action,Notes,ModifiedStatus,ModifiedDueDate,Updated,UpdatedBy)
   SELECT InvoiceKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,$action,$notes,$status,$due,$updated,$by
   FROM PurchaseLines WHERE InvoiceKey=$key LIMIT 1
   ON CONFLICT(FollowUpKey) DO UPDATE SET
    Action=CASE WHEN excluded.Action<>'' AND (FollowUp.Action IS NULL OR FollowUp.Action='' OR excluded.Updated>=COALESCE(FollowUp.Updated,'')) THEN excluded.Action ELSE FollowUp.Action END,
    Notes=CASE WHEN excluded.Notes<>'' AND (FollowUp.Notes IS NULL OR FollowUp.Notes='' OR excluded.Updated>=COALESCE(FollowUp.Updated,'')) THEN excluded.Notes ELSE FollowUp.Notes END,
    ModifiedStatus=CASE WHEN excluded.ModifiedStatus IS NOT NULL AND
     (FollowUp.ModifiedStatus IS NULL OR excluded.Updated>=COALESCE(FollowUp.Updated,'')) THEN excluded.ModifiedStatus ELSE FollowUp.ModifiedStatus END,
    ModifiedDueDate=CASE WHEN excluded.ModifiedDueDate IS NOT NULL AND
     (FollowUp.ModifiedDueDate IS NULL OR excluded.Updated>=COALESCE(FollowUp.Updated,'')) THEN excluded.ModifiedDueDate ELSE FollowUp.ModifiedDueDate END,
    Updated=CASE WHEN excluded.Updated>=COALESCE(FollowUp.Updated,'') THEN excluded.Updated ELSE FollowUp.Updated END,
    UpdatedBy=CASE WHEN excluded.Updated>=COALESCE(FollowUp.Updated,'') THEN excluded.UpdatedBy ELSE FollowUp.UpdatedBy END;
   """;
  Add(q,"$key",key);Add(q,"$action",r.Action);Add(q,"$notes",r.Notes);
  Add(q,"$status",invoiceLevel?status:null);Add(q,"$due",invoiceLevel?due:null);
  Add(q,"$updated",First(r.Updated,DateTimeOffset.UtcNow.ToString("O")));Add(q,"$by",First(r.UpdatedBy,"Legacy Migration"));
  await q.ExecuteNonQueryAsync(ct);
 }
 private static async Task ArchiveAsync(SqliteConnection c,SqliteTransaction tx,LegacyFollowUpRow r,bool matched,string reason,string importedAt,CancellationToken ct)
 {
  var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{r.SourceFile}|{r.SourceRowNumber}|{r.Branch}|{r.TrxDate}|{r.TrxTime}|{r.MembershipId}|{r.ItemCode}")));
  var q=c.CreateCommand();q.Transaction=tx;q.CommandText="""
   INSERT INTO LegacyFollowUpRows(LegacyRowKey,SourceFile,SourceRowNumber,Branch,LoyaltyPhone,DueDate,TrxDate,TrxTime,LoyaltyName,MembershipId,Action,Notes,Updated,UpdatedBy,OriginalStatus,StatusUpdated,ModifiedDueDate,ModifiedDate,ItemCode,ImportedAt,Matched,MatchReason)
   VALUES($key,$file,$row,$branch,$phone,$due,$date,$time,$name,$member,$action,$notes,$updated,$by,$status,$statusAt,$modDue,$modAt,$code,$at,$matched,$reason)
   ON CONFLICT(LegacyRowKey) DO UPDATE SET ImportedAt=excluded.ImportedAt,Matched=excluded.Matched,MatchReason=excluded.MatchReason;
   """;
  Add(q,"$key",key);Add(q,"$file",r.SourceFile);Add(q,"$row",r.SourceRowNumber);Add(q,"$branch",r.Branch);Add(q,"$phone",r.LoyaltyPhone);
  Add(q,"$due",r.DueDate);Add(q,"$date",r.TrxDate);Add(q,"$time",r.TrxTime);Add(q,"$name",r.LoyaltyName);Add(q,"$member",r.MembershipId);
  Add(q,"$action",r.Action);Add(q,"$notes",r.Notes);Add(q,"$updated",r.Updated);Add(q,"$by",r.UpdatedBy);Add(q,"$status",r.Status);
  Add(q,"$statusAt",r.StatusUpdated);Add(q,"$modDue",r.ModifiedDueDate);Add(q,"$modAt",r.ModifiedDate);Add(q,"$code",r.ItemCode);
  Add(q,"$at",importedAt);Add(q,"$matched",matched?1:0);Add(q,"$reason",reason);await q.ExecuteNonQueryAsync(ct);
 }
 private static string? NormalizeStatus(string s)=>s.Equals("complete",StringComparison.OrdinalIgnoreCase)?"Complete":s.Equals("incomplete",StringComparison.OrdinalIgnoreCase)?"Incomplete":null;
 private static string? NormalizeDate(string s)=>DateOnly.TryParse(s,CultureInfo.InvariantCulture,DateTimeStyles.None,out var d)?d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture):null;
 private static string First(params string[] s)=>s.FirstOrDefault(x=>!string.IsNullOrWhiteSpace(x))??"";
 private static void Add(SqliteCommand c,string n,object? v)=>c.Parameters.AddWithValue(n,v??DBNull.Value);
}
