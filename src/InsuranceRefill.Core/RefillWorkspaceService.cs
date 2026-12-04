using System.Globalization;
using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed record PurchaseLineView(
 string PurchaseLineKey,string InvoiceKey,string MembershipId,string Branch,string FullTrxTime,
 string TrxDate,string TrxTime,string LoyaltyName,string LoyaltyPhone,string ItemCode,string Description,
 decimal Quantity,decimal PreNetValue,decimal AverageQuantity,decimal NetValueSum,bool IsMilk,
 string CalculatedDueDate,string? ModifiedDueDate,string? InvoiceModifiedDueDate,string AutoStatus,string? ModifiedStatus,
 string UpdatedAt,string? UpdatedBy)
{
 public decimal InvoicePreNetSum { get; init; }
 public string? Notes { get; init; }
 public string EffectiveDueDate=>!string.IsNullOrWhiteSpace(ModifiedDueDate)?ModifiedDueDate!:
  !string.IsNullOrWhiteSpace(InvoiceModifiedDueDate)?InvoiceModifiedDueDate!:CalculatedDueDate;
 public string EffectiveStatus=>string.IsNullOrWhiteSpace(ModifiedStatus)?AutoStatus:ModifiedStatus!;
 public bool IsComplete=>string.Equals(EffectiveStatus,"Complete",StringComparison.OrdinalIgnoreCase);
 public bool HasModifiedDueDate=>!string.IsNullOrWhiteSpace(ModifiedDueDate)||!string.IsNullOrWhiteSpace(InvoiceModifiedDueDate);
 public string? Action { get; init; }
 public string NphiesPayerCode { get; init; } = "";
 public string? HistoryInvoiceColor { get; init; }
}
public sealed record DueCalendarItem(string DueDate,int CustomerCount,int IncompleteCustomers,int InvoiceCount,int LineCount);
public sealed record SalesDataRange(string FromDate,string ToDate,int LineCount,int InvoiceCount);
public sealed record MonthlyAnalyticsSummary(string Month,int Total,int Complete,int Incomplete,int Approved,decimal TotalValue,decimal ApprovedValue,IReadOnlyDictionary<int,int> Actions);
public sealed record SavedPrescriptionSummary(string Id,string InvoiceKey,string MembershipId,string Branch,string LoyaltyPhone,string LoyaltyName,string DueDate,string CreatedAt,string CreatedBy,int LineCount);
public sealed record SavedPrescriptionLine(string ItemCode,string Description,decimal Quantity,decimal PreNetValue);
public sealed record FollowUpView(string InvoiceKey,string Branch,string LoyaltyPhone,string MembershipId,string TrxDate,
 string TrxTime,string LoyaltyName,string? Action,string? Notes,string? Updated,string? UpdatedBy,
 string? ModifiedStatus,string? ModifiedDueDate);

public sealed class RefillWorkspaceService(Database database)
{
 public static readonly string[] Actions=[
  "Customer ineligible for refill","Not contacted","Contacted with no answer",
  "Contacted – customer approved refill","Contacted – customer rejected refill"];

 public async Task<int> DeleteBranchDataAsync(string branch,CancellationToken ct=default)
 {
  branch=(branch??"").Trim();
  if(branch.Length==0)throw new ArgumentException("Branch is required.",nameof(branch));
  await using var c=await database.OpenAsync(ct);
  await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  try
  {
   var countCmd=c.CreateCommand();countCmd.Transaction=tx;
   countCmd.CommandText="SELECT COUNT(*) FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE;";
   Add(countCmd,"$branch",branch);
   var lineCount=Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
   var delete=c.CreateCommand();delete.Transaction=tx;
   delete.CommandText="""
    DELETE FROM PurchaseLineOverrides
     WHERE PurchaseLineKey IN (SELECT PurchaseLineKey FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE);
    DELETE FROM FollowUp WHERE Branch=$branch COLLATE NOCASE;
    DELETE FROM LegacyFollowUpRows WHERE Branch=$branch COLLATE NOCASE;
    DELETE FROM SavedPrescriptions WHERE Branch=$branch COLLATE NOCASE;
    DELETE FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE;
    DELETE FROM Users WHERE Role='user' AND Branch=$branch COLLATE NOCASE;
    """;
   Add(delete,"$branch",branch);
   await delete.ExecuteNonQueryAsync(ct);
   await tx.CommitAsync(ct);
   return lineCount;
  }
  catch
  {
   await tx.RollbackAsync(ct);
   throw;
  }
 }

 public async Task<IReadOnlyList<string>> GetBranchesAsync(CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();q.CommandText="SELECT UPPER(Branch) FROM (SELECT Branch FROM PurchaseLines UNION SELECT Branch FROM Users WHERE Role='user' AND Approval='approved' AND Branch<>'') WHERE Branch<>'' GROUP BY UPPER(Branch) ORDER BY UPPER(Branch);";
  var list=new List<string>();await using var rd=await q.ExecuteReaderAsync(ct);while(await rd.ReadAsync(ct))list.Add(rd.GetString(0));return list;
 }

 public async Task<IReadOnlyList<DueCalendarItem>> GetCalendarAsync(string month,string? branch=null,CancellationToken ct=default)
 {
  if(month.Length!=7||!DateOnly.TryParseExact(month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   throw new ArgumentException("Month must use yyyy-MM format.",nameof(month));
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="""
   SELECT COALESCE(NULLIF(o.ModifiedDueDate,''),NULLIF(f.ModifiedDueDate,''),p.CalculatedDueDate) AS DueDate,
    COUNT(DISTINCT CASE WHEN EXISTS (
      SELECT 1 FROM PurchaseLines pending
      LEFT JOIN PurchaseLineOverrides pendingOverride ON pendingOverride.PurchaseLineKey=pending.PurchaseLineKey
      LEFT JOIN FollowUp pendingFollowUp ON pendingFollowUp.InvoiceKey=pending.InvoiceKey
      WHERE pending.InvoiceKey=p.InvoiceKey
       AND COALESCE(NULLIF(pendingOverride.ModifiedStatus,''),NULLIF(pendingFollowUp.ModifiedStatus,''),pending.AutoStatus)!='Complete'
    ) THEN COALESCE(NULLIF(TRIM(p.MembershipId),''),NULLIF(TRIM(p.LoyaltyPhone),''),p.InvoiceKey) END) AS CustomerCount,
    COUNT(DISTINCT CASE WHEN COALESCE(NULLIF(o.ModifiedStatus,''),NULLIF(f.ModifiedStatus,''),p.AutoStatus)!='Complete' THEN COALESCE(NULLIF(TRIM(p.MembershipId),''),NULLIF(TRIM(p.LoyaltyPhone),''),p.InvoiceKey) END) AS IncompleteCustomers,
    COUNT(DISTINCT p.InvoiceKey) AS InvoiceCount,COUNT(*) AS LineCount
   FROM PurchaseLines p
   LEFT JOIN PurchaseLineOverrides o ON o.PurchaseLineKey=p.PurchaseLineKey
   LEFT JOIN FollowUp f ON f.InvoiceKey=p.InvoiceKey
   WHERE substr(COALESCE(NULLIF(o.ModifiedDueDate,''),NULLIF(f.ModifiedDueDate,''),p.CalculatedDueDate),1,7)=$month
    AND ($branch IS NULL OR p.Branch=$branch COLLATE NOCASE)
   GROUP BY DueDate ORDER BY DueDate;
   """;
  cmd.Parameters.AddWithValue("$month",month);Add(cmd,"$branch",branch);var result=new List<DueCalendarItem>();
  await using var rd=await cmd.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))result.Add(new DueCalendarItem(rd.GetString(0),rd.GetInt32(1),rd.GetInt32(2),rd.GetInt32(3),rd.GetInt32(4)));
  return result;
 }

 public async Task<IReadOnlyList<PurchaseLineView>> GetDueLinesAsync(string dueDate,decimal? minInvoiceNet=null,decimal? maxInvoiceNet=null,string? branch=null,CancellationToken ct=default)
 {
  if(!DateOnly.TryParseExact(dueDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   throw new ArgumentException("Due date must use yyyy-MM-dd.",nameof(dueDate));
  return (await ReadLinesAsync(null,dueDate,branch,ct))
   .Where(x=>(!minInvoiceNet.HasValue||x.NetValueSum>=minInvoiceNet.Value)&&(!maxInvoiceNet.HasValue||x.NetValueSum<=maxInvoiceNet.Value))
   .OrderBy(x=>x.LoyaltyName,StringComparer.CurrentCultureIgnoreCase).ThenBy(x=>x.LoyaltyPhone)
   .ThenBy(x=>x.TrxTime).ThenBy(x=>x.ItemCode).ToList();
 }

 public async Task<IReadOnlyList<PurchaseLineView>> GetDueExploreSnapshotAsync(string dueDate,string? branch=null,CancellationToken ct=default)
 {
  if(!DateOnly.TryParseExact(dueDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   throw new ArgumentException("Due date must use yyyy-MM-dd.",nameof(dueDate));
  return (await ReadLinesAsync(null,dueDate,branch,ct,true))
   .OrderBy(x=>x.LoyaltyName,StringComparer.CurrentCultureIgnoreCase).ThenBy(x=>x.TrxTime).ThenBy(x=>x.ItemCode).ToList();
 }

 public async Task<IReadOnlyList<PurchaseLineView>> GetDueExplorePeriodSnapshotAsync(string fromDate,string toDate,string? branch=null,CancellationToken ct=default)
 {
  if(!DateOnly.TryParseExact(fromDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var from)||
     !DateOnly.TryParseExact(toDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var to))
   throw new ArgumentException("Explore period dates must use yyyy-MM-dd.");
  if(from>to)throw new ArgumentException("Explore period start date must be on or before its end date.");
  return (await ReadLinesAsync(null,fromDate,branch,ct,true,dueDateTo:toDate))
   .OrderBy(x=>x.EffectiveDueDate,StringComparer.Ordinal).ThenBy(x=>x.LoyaltyName,StringComparer.CurrentCultureIgnoreCase)
   .ThenBy(x=>x.TrxTime).ThenBy(x=>x.ItemCode).ToList();
 }

 public async Task<IReadOnlyList<PurchaseLineView>> GetInvoiceLinesAsync(string invoiceKey,string? branch=null,CancellationToken ct=default)
 {
  if(string.IsNullOrWhiteSpace(invoiceKey))throw new ArgumentException("Invoice key is required.",nameof(invoiceKey));
  return (await ReadLinesAsync(invoiceKey,null,branch,ct)).OrderBy(x=>x.ItemCode,StringComparer.OrdinalIgnoreCase).ToList();
 }

 public async Task<IReadOnlyList<PurchaseLineView>> SearchMemberAsync(string query,string? branch=null,CancellationToken ct=default)
 {
  query=(query??"").Trim();
  if(query.Length<4)throw new ArgumentException("Enter at least 4 characters of Membership ID, mobile number or Item Code.");

  // Keep the original OrdinalIgnoreCase / digits-only matching semantics, but execute
  // the predicates in SQLite so only matching purchase lines are materialized in .NET.
  var digits=new string(query.Where(char.IsDigit).ToArray()).TrimStart('0');
  var found=await ReadLinesAsync(null,null,branch,ct,false,query,digits.Length>=6?digits:null);
  if(found.Select(x=>string.IsNullOrWhiteSpace(x.MembershipId)?x.LoyaltyPhone:x.MembershipId)
     .Distinct(StringComparer.OrdinalIgnoreCase).Count()>50)
   throw new InvalidOperationException("More than 50 customers match. Enter more of the Membership ID, mobile number or Item Code.");
  return found.OrderByDescending(x=>x.FullTrxTime).ThenBy(x=>x.ItemCode).ToList();
 }

 public async Task<FollowUpView?> GetFollowUpAsync(string invoiceKey,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,Action,Notes,Updated,UpdatedBy,ModifiedStatus,ModifiedDueDate FROM FollowUp WHERE FollowUpKey=$key OR InvoiceKey=$key LIMIT 1;";
  cmd.Parameters.AddWithValue("$key",invoiceKey);await using var rd=await cmd.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct))return null;string? S(int i)=>rd.IsDBNull(i)?null:rd.GetString(i);
  return new FollowUpView(S(0)??invoiceKey,S(1)??"",S(2)??"",S(3)??"",S(4)??"",S(5)??"",S(6)??"",
   S(7),S(8),S(9),S(10),S(11),S(12));
 }

 public async Task SaveFollowUpAsync(string invoiceKey,string action,string notes,string updatedBy,CancellationToken ct=default)
 {
  if(!Actions.Contains(action,StringComparer.Ordinal)&&!string.IsNullOrWhiteSpace(action))
   throw new ArgumentException("Select one of the five original follow-up actions.",nameof(action));
  notes=(notes??"").Replace("\r","").Trim();if(notes.Length>1000)notes=notes[..1000];
  if(string.IsNullOrWhiteSpace(action)&&notes.Length==0)throw new InvalidOperationException("Choose an action or enter a note.");
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var meta=c.CreateCommand();meta.Transaction=tx;
  meta.CommandText="SELECT Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName FROM PurchaseLines WHERE InvoiceKey=$key LIMIT 1;";
  Add(meta,"$key",invoiceKey);var values=new string[6];
  await using(var rd=await meta.ExecuteReaderAsync(ct))
  {if(!await rd.ReadAsync(ct))throw new InvalidOperationException("Invoice not found. Refresh the workspace.");for(var i=0;i<6;i++)values[i]=rd.IsDBNull(i)?"":rd.GetString(i);}
  var now=DateTimeOffset.UtcNow.ToString("O");var up=c.CreateCommand();up.Transaction=tx;
  up.CommandText="""
   INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,Action,Notes,Updated,UpdatedBy)
   VALUES($key,$key,$branch,$phone,$member,$date,$time,$name,$action,$notes,$updated,$by)
   ON CONFLICT(FollowUpKey) DO UPDATE SET Action=excluded.Action,Notes=excluded.Notes,Updated=excluded.Updated,
    UpdatedBy=excluded.UpdatedBy,Branch=excluded.Branch,LoyaltyPhone=excluded.LoyaltyPhone,
    MembershipId=excluded.MembershipId,TrxDate=excluded.TrxDate,TrxTime=excluded.TrxTime,LoyaltyName=excluded.LoyaltyName;
   """;
  Add(up,"$key",invoiceKey);Add(up,"$branch",values[0]);Add(up,"$phone",values[1]);Add(up,"$member",values[2]);
  Add(up,"$date",values[3]);Add(up,"$time",values[4]);Add(up,"$name",values[5]);Add(up,"$action",action);
  Add(up,"$notes",notes);Add(up,"$updated",now);Add(up,"$by",updatedBy);
  await up.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
 }

 public Task SetLineStatusAsync(string lineKey,string status,string updatedBy,CancellationToken ct=default)
 {
  if(status is not ("Complete" or "Incomplete"))throw new ArgumentException("Status must be Complete or Incomplete.");
  return UpdateLineOverrideAsync(lineKey,status,null,false,updatedBy,ct);
 }
 public async Task SetInvoiceStatusAsync(string invoiceKey,string status,string updatedBy,CancellationToken ct=default)
 {
  if(status is not ("Complete" or "Incomplete"))throw new ArgumentException("Status must be Complete or Incomplete.");
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var now=DateTimeOffset.UtcNow.ToString("O");
  // Card-level status is applied to every current line and retained on FollowUp so future
  // lines in the same invoice inherit it. Effective status prefers a line override, then
  // the invoice-level ModifiedStatus, then the automatically calculated line status.
  var lines=c.CreateCommand();lines.Transaction=tx;lines.CommandText="""
   INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,UpdatedAt,UpdatedBy)
   SELECT PurchaseLineKey,$status,$at,$by FROM PurchaseLines WHERE InvoiceKey=$invoice
   ON CONFLICT(PurchaseLineKey) DO UPDATE SET
    ModifiedStatus=excluded.ModifiedStatus,UpdatedAt=excluded.UpdatedAt,UpdatedBy=excluded.UpdatedBy;
   """;
  Add(lines,"$status",status);Add(lines,"$at",now);Add(lines,"$by",updatedBy);Add(lines,"$invoice",invoiceKey);
  if(await lines.ExecuteNonQueryAsync(ct)==0)throw new InvalidOperationException("Invoice not found.");

  var follow=c.CreateCommand();follow.Transaction=tx;follow.CommandText="""
   INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,ModifiedStatus,Updated,UpdatedBy)
   SELECT InvoiceKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,$status,$at,$by
   FROM PurchaseLines WHERE InvoiceKey=$invoice LIMIT 1
   ON CONFLICT(FollowUpKey) DO UPDATE SET ModifiedStatus=excluded.ModifiedStatus,Updated=excluded.Updated,UpdatedBy=excluded.UpdatedBy;
   """;
  Add(follow,"$status",status);Add(follow,"$at",now);Add(follow,"$by",updatedBy);Add(follow,"$invoice",invoiceKey);
  await follow.ExecuteNonQueryAsync(ct);
  await tx.CommitAsync(ct);
 }

 public Task SetLineDueDateAsync(string lineKey,string? newDueDate,string updatedBy,CancellationToken ct=default)
 {
  ValidateDueDate(newDueDate);return UpdateLineOverrideAsync(lineKey,null,newDueDate,true,updatedBy,ct);
 }
 public async Task SetInvoiceDueDateAsync(string invoiceKey,string? newDueDate,string updatedBy,CancellationToken ct=default)
 {
  ValidateDueDate(newDueDate);
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText="""
   INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,ModifiedDueDate,Updated,UpdatedBy)
   SELECT InvoiceKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,$due,$at,$by
   FROM PurchaseLines WHERE InvoiceKey=$invoice LIMIT 1
   ON CONFLICT(FollowUpKey) DO UPDATE SET ModifiedDueDate=excluded.ModifiedDueDate,Updated=excluded.Updated,UpdatedBy=excluded.UpdatedBy;
   """;
  Add(cmd,"$due",newDueDate??"");Add(cmd,"$at",DateTimeOffset.UtcNow.ToString("O"));Add(cmd,"$by",updatedBy);Add(cmd,"$invoice",invoiceKey);
  if(await cmd.ExecuteNonQueryAsync(ct)==0)throw new InvalidOperationException("Invoice not found.");
  await tx.CommitAsync(ct);
 }
 public Task ResetLineStatusAsync(string lineKey,string updatedBy,CancellationToken ct=default)=>UpdateLineOverrideAsync(lineKey,null,null,false,updatedBy,ct,true);
 public Task ResetLineDueDateAsync(string lineKey,string updatedBy,CancellationToken ct=default)=>UpdateLineOverrideAsync(lineKey,null,null,true,updatedBy,ct,true);

 public async Task ResetInvoiceOverridesAsync(string invoiceKey,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var del=c.CreateCommand();del.Transaction=tx;
  del.CommandText="DELETE FROM PurchaseLineOverrides WHERE PurchaseLineKey IN (SELECT PurchaseLineKey FROM PurchaseLines WHERE InvoiceKey=$key);";
  Add(del,"$key",invoiceKey);await del.ExecuteNonQueryAsync(ct);
  var follow=c.CreateCommand();follow.Transaction=tx;
  follow.CommandText="UPDATE FollowUp SET ModifiedStatus=NULL,ModifiedDueDate=NULL,Updated=$at,UpdatedBy=$by WHERE InvoiceKey=$key OR FollowUpKey=$key;";
  Add(follow,"$at",DateTimeOffset.UtcNow.ToString("O"));Add(follow,"$by",Environment.UserName);Add(follow,"$key",invoiceKey);
  await follow.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
 }

 private async Task UpdateLineOverrideAsync(string lineKey,string? status,string? due,bool dueField,string updatedBy,CancellationToken ct,bool reset=false)
 {
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var exists=c.CreateCommand();exists.Transaction=tx;exists.CommandText="SELECT 1 FROM PurchaseLines WHERE PurchaseLineKey=$key;";
  Add(exists,"$key",lineKey);if(await exists.ExecuteScalarAsync(ct)is null)throw new InvalidOperationException("Purchase line not found. Refresh the workspace.");
  var cmd=c.CreateCommand();cmd.Transaction=tx;var now=DateTimeOffset.UtcNow.ToString("O");
  if(reset)cmd.CommandText=dueField?
   "UPDATE PurchaseLineOverrides SET ModifiedDueDate=NULL,UpdatedAt=$at,UpdatedBy=$by WHERE PurchaseLineKey=$key;":
   "UPDATE PurchaseLineOverrides SET ModifiedStatus=NULL,UpdatedAt=$at,UpdatedBy=$by WHERE PurchaseLineKey=$key;";
  else if(dueField)cmd.CommandText="INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedDueDate,UpdatedAt,UpdatedBy) VALUES($key,$due,$at,$by) ON CONFLICT(PurchaseLineKey) DO UPDATE SET ModifiedDueDate=excluded.ModifiedDueDate,UpdatedAt=excluded.UpdatedAt,UpdatedBy=excluded.UpdatedBy;";
  else cmd.CommandText="INSERT INTO PurchaseLineOverrides(PurchaseLineKey,ModifiedStatus,UpdatedAt,UpdatedBy) VALUES($key,$status,$at,$by) ON CONFLICT(PurchaseLineKey) DO UPDATE SET ModifiedStatus=excluded.ModifiedStatus,UpdatedAt=excluded.UpdatedAt,UpdatedBy=excluded.UpdatedBy;";
  Add(cmd,"$key",lineKey);Add(cmd,"$at",now);Add(cmd,"$by",updatedBy);
  if(dueField&&!reset)Add(cmd,"$due",due??"");if(!dueField&&!reset)Add(cmd,"$status",status??"");
  await cmd.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
 }

 public async Task<SalesDataRange> GetSalesDataRangeAsync(string? branch=null,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT COALESCE(MIN(NULLIF(TrxDate,'')),''),COALESCE(MAX(NULLIF(TrxDate,'')), ''),COUNT(*),COUNT(DISTINCT InvoiceKey) FROM PurchaseLines WHERE ($branch IS NULL OR Branch=$branch COLLATE NOCASE);";
  Add(cmd,"$branch",branch);await using var rd=await cmd.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct))return new SalesDataRange("","",0,0);
  return new SalesDataRange(rd.GetString(0),rd.GetString(1),rd.GetInt32(2),rd.GetInt32(3));
 }

 public async Task<int> DeletePeriodAsync(string fromDate,string toDate,string? branch=null,CancellationToken ct=default)
 {
  if(!DateOnly.TryParseExact(fromDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var from)||
     !DateOnly.TryParseExact(toDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var to)||from>to)
   throw new ArgumentException("Choose a valid date range; From must not be after To.");
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  // Keep line overrides as durable identity-keyed records. If the same purchase line is
  // imported again later, its manual status and due date are restored by the exact key.
  // A different MembershipId / FullTrxTime / Branch / ItemCode produces a different key
  // and therefore cannot inherit these overrides.
  var delete=c.CreateCommand();delete.Transaction=tx;
  delete.CommandText="DELETE FROM PurchaseLines WHERE TrxDate BETWEEN $from AND $to AND ($branch IS NULL OR Branch=$branch COLLATE NOCASE);";
  Add(delete,"$from",fromDate);Add(delete,"$to",toDate);Add(delete,"$branch",branch);
  var count=await delete.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);return count;
 }

 public async Task<MonthlyAnalyticsSummary> GetMonthlyAnalyticsAsync(string month,string? branch=null,CancellationToken ct=default)
 {
  if(month.Length!=7||!DateOnly.TryParseExact(month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   throw new ArgumentException("Month must use yyyy-MM format.",nameof(month));
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="""
   SELECT COALESCE(NULLIF(TRIM(p.MembershipId),''),p.InvoiceKey) AS CustomerKey,
    COALESCE(NULLIF(o.ModifiedDueDate,''),NULLIF(f.ModifiedDueDate,''),p.CalculatedDueDate) AS DueDate,
    SUM(p.PreNetValue) AS PreNetValue,
    MAX(CASE WHEN COALESCE(NULLIF(o.ModifiedStatus,''),NULLIF(f.ModifiedStatus,''),p.AutoStatus)='Complete' THEN 0 ELSE 1 END) AS IsIncomplete,
    MAX(CASE f.Action
      WHEN 'Customer ineligible for refill' THEN 1
      WHEN 'Not contacted' THEN 2
      WHEN 'Contacted with no answer' THEN 3
      WHEN 'Contacted – customer approved refill' THEN 4
      WHEN 'Contacted – customer rejected refill' THEN 5
      ELSE 0 END) AS ActionCode
   FROM PurchaseLines p
   LEFT JOIN PurchaseLineOverrides o ON o.PurchaseLineKey=p.PurchaseLineKey
   LEFT JOIN FollowUp f ON f.InvoiceKey=p.InvoiceKey
   WHERE substr(COALESCE(NULLIF(o.ModifiedDueDate,''),NULLIF(f.ModifiedDueDate,''),p.CalculatedDueDate),1,7)=$month
    AND ($branch IS NULL OR p.Branch=$branch COLLATE NOCASE)
   GROUP BY CustomerKey,DueDate;
   """;
  cmd.Parameters.AddWithValue("$month",month);Add(cmd,"$branch",branch);
  var total=0;var complete=0;var approved=0;decimal totalValue=0,approvedValue=0;
  var actions=new Dictionary<int,int>();
  await using var rd=await cmd.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))
  {
   total++;var value=Convert.ToDecimal(rd.GetDouble(2));var incomplete=rd.GetInt64(3)!=0;var action=rd.GetInt32(4);
   if(!incomplete)complete++;if(action==4){approved++;approvedValue+=value;}
   totalValue+=value;actions[action]=actions.GetValueOrDefault(action)+1;
  }
  return new MonthlyAnalyticsSummary(month,total,complete,total-complete,approved,
   Math.Round(totalValue,2),Math.Round(approvedValue,2),actions);
 }

 public async Task<string> SavePrescriptionAsync(string invoiceKey,string createdBy,CancellationToken ct=default)
 {
  var lines=await GetInvoiceLinesAsync(invoiceKey,null,ct);
  if(lines.Count==0)throw new InvalidOperationException("Invoice not found; refresh history and try again.");
  var first=lines[0];var id=Guid.NewGuid().ToString("N");var created=DateTimeOffset.UtcNow.ToString("O");
  await using var c=await database.OpenAsync(ct);await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var head=c.CreateCommand();head.Transaction=tx;
  head.CommandText="INSERT INTO SavedPrescriptions(Id,InvoiceKey,MembershipId,Branch,LoyaltyPhone,LoyaltyName,DueDate,CreatedAt,CreatedBy) VALUES($id,$invoice,$member,$branch,$phone,$name,$due,$at,$by);";
  Add(head,"$id",id);Add(head,"$invoice",invoiceKey);Add(head,"$member",first.MembershipId);Add(head,"$branch",first.Branch);
  Add(head,"$phone",first.LoyaltyPhone);Add(head,"$name",first.LoyaltyName);Add(head,"$due",first.EffectiveDueDate);Add(head,"$at",created);Add(head,"$by",createdBy);
  await head.ExecuteNonQueryAsync(ct);
  foreach(var line in lines)
  {
   var cmd=c.CreateCommand();cmd.Transaction=tx;
   cmd.CommandText="INSERT INTO SavedPrescriptionLines(PrescriptionId,ItemCode,Description,Quantity,PreNetValue) VALUES($id,$code,$description,$quantity,$value);";
   Add(cmd,"$id",id);Add(cmd,"$code",line.ItemCode);Add(cmd,"$description",line.Description);
   Add(cmd,"$quantity",line.Quantity);Add(cmd,"$value",line.PreNetValue);await cmd.ExecuteNonQueryAsync(ct);
  }
  await tx.CommitAsync(ct);return id;
 }

 public async Task<IReadOnlyList<SavedPrescriptionSummary>> SearchSavedPrescriptionsAsync(string query,string? branch=null,CancellationToken ct=default)
 {
  query=(query??"").Trim();if(query.Length<3)throw new ArgumentException("Enter at least 3 characters to search saved prescriptions.");
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="""
   SELECT s.Id,s.InvoiceKey,s.MembershipId,s.Branch,s.LoyaltyPhone,s.LoyaltyName,s.DueDate,s.CreatedAt,s.CreatedBy,
    (SELECT COUNT(*) FROM SavedPrescriptionLines l WHERE l.PrescriptionId=s.Id) AS LineCount
   FROM SavedPrescriptions s
   WHERE ($branch IS NULL OR s.Branch=$branch COLLATE NOCASE)
    AND (s.MembershipId LIKE $query OR s.LoyaltyPhone LIKE $query OR EXISTS(
     SELECT 1 FROM SavedPrescriptionLines l WHERE l.PrescriptionId=s.Id AND l.ItemCode LIKE $query))
   ORDER BY s.CreatedAt DESC LIMIT 200;
   """;
  Add(cmd,"$branch",branch);Add(cmd,"$query","%"+query+"%");var result=new List<SavedPrescriptionSummary>();
  await using var rd=await cmd.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))result.Add(new SavedPrescriptionSummary(rd.GetString(0),rd.GetString(1),rd.GetString(2),rd.GetString(3),
   rd.GetString(4),rd.GetString(5),rd.GetString(6),rd.GetString(7),rd.GetString(8),rd.GetInt32(9)));
  return result;
 }

 public async Task<IReadOnlyList<SavedPrescriptionLine>> GetSavedPrescriptionLinesAsync(string id,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT ItemCode,Description,Quantity,PreNetValue FROM SavedPrescriptionLines WHERE PrescriptionId=$id ORDER BY ItemCode;";
  Add(cmd,"$id",id);var result=new List<SavedPrescriptionLine>();await using var rd=await cmd.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))result.Add(new SavedPrescriptionLine(rd.GetString(0),rd.GetString(1),Convert.ToDecimal(rd.GetDouble(2)),Convert.ToDecimal(rd.GetDouble(3))));
  return result;
 }

 private async Task<List<PurchaseLineView>> ReadLinesAsync(string? invoiceKey,string? dueDate,string? branch,CancellationToken ct,bool includeAllInvoiceLinesForDueDate=false,string? searchQuery=null,string? phoneDigits=null,string? dueDateTo=null)
  {
   await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
   if(searchQuery is not null)
   {
    c.CreateFunction<string?,string?,int>("contains_ordinal_ignore_case",
     (value,needle)=>!string.IsNullOrEmpty(value)&&!string.IsNullOrEmpty(needle)&&
      value.Contains(needle,StringComparison.OrdinalIgnoreCase)?1:0);
    c.CreateFunction<string?,string?,int>("ends_with_digits",
     (value,suffix)=>
     {
      if(string.IsNullOrEmpty(suffix))return 0;
      var normalized=new string((value??"").Where(char.IsDigit).ToArray());
      return normalized.EndsWith(suffix,StringComparison.Ordinal)?1:0;
     });
   }
   var searchSql=searchQuery is null?string.Empty:"""
    AND (
     contains_ordinal_ignore_case(p.MembershipId,$searchQuery)=1
     OR contains_ordinal_ignore_case(p.ItemCode,$searchQuery)=1
     OR ($phoneDigits IS NOT NULL AND ends_with_digits(p.LoyaltyPhone,$phoneDigits)=1)
    )
    """;
   cmd.CommandText=$"""
   SELECT p.PurchaseLineKey,p.InvoiceKey,p.MembershipId,p.Branch,p.FullTrxTime,p.TrxDate,p.TrxTime,
    p.LoyaltyName,p.LoyaltyPhone,p.ItemCode,p.Description,p.Quantity,p.PreNetValue,p.AverageQuantity,
    p.NetValueSum,p.IsMilk,p.CalculatedDueDate,o.ModifiedDueDate,f.ModifiedDueDate,p.AutoStatus,
    COALESCE(NULLIF(o.ModifiedStatus,''),NULLIF(f.ModifiedStatus,'')),p.UpdatedAt,COALESCE(o.UpdatedBy,f.UpdatedBy),
    SUM(p.PreNetValue) OVER (PARTITION BY p.InvoiceKey),f.Notes,f.Action,p.NphiesPayerCode
   FROM PurchaseLines p
   LEFT JOIN PurchaseLineOverrides o ON o.PurchaseLineKey=p.PurchaseLineKey
   LEFT JOIN FollowUp f ON f.InvoiceKey=p.InvoiceKey
   WHERE ($invoice IS NULL OR p.InvoiceKey=$invoice)
    AND (
     $dueDate IS NULL
     OR (
      $dueDateTo IS NULL AND (
       ($includeAllInvoiceLinesForDueDate=0 AND COALESCE(NULLIF(o.ModifiedDueDate,''),NULLIF(f.ModifiedDueDate,''),p.CalculatedDueDate)=$dueDate)
       OR ($includeAllInvoiceLinesForDueDate=1 AND p.InvoiceKey IN (
        SELECT p2.InvoiceKey FROM PurchaseLines p2
        LEFT JOIN PurchaseLineOverrides o2 ON o2.PurchaseLineKey=p2.PurchaseLineKey
        LEFT JOIN FollowUp f2 ON f2.InvoiceKey=p2.InvoiceKey
        WHERE COALESCE(NULLIF(o2.ModifiedDueDate,''),NULLIF(f2.ModifiedDueDate,''),p2.CalculatedDueDate)=$dueDate
         AND ($branch IS NULL OR p2.Branch=$branch COLLATE NOCASE)
       ))
      )
     )
     OR (
      $dueDateTo IS NOT NULL AND (
       ($includeAllInvoiceLinesForDueDate=0 AND COALESCE(NULLIF(o.ModifiedDueDate,''),NULLIF(f.ModifiedDueDate,''),p.CalculatedDueDate) BETWEEN $dueDate AND $dueDateTo)
       OR ($includeAllInvoiceLinesForDueDate=1 AND p.InvoiceKey IN (
        SELECT p2.InvoiceKey FROM PurchaseLines p2
        LEFT JOIN PurchaseLineOverrides o2 ON o2.PurchaseLineKey=p2.PurchaseLineKey
        LEFT JOIN FollowUp f2 ON f2.InvoiceKey=p2.InvoiceKey
        WHERE COALESCE(NULLIF(o2.ModifiedDueDate,''),NULLIF(f2.ModifiedDueDate,''),p2.CalculatedDueDate) BETWEEN $dueDate AND $dueDateTo
         AND ($branch IS NULL OR p2.Branch=$branch COLLATE NOCASE)
       ))
      )
     )
    )
    AND ($branch IS NULL OR p.Branch=$branch COLLATE NOCASE)
    {searchSql};
   """;
  Add(cmd,"$invoice",invoiceKey);Add(cmd,"$dueDate",dueDate);Add(cmd,"$dueDateTo",dueDateTo);Add(cmd,"$branch",branch);
  Add(cmd,"$includeAllInvoiceLinesForDueDate",includeAllInvoiceLinesForDueDate?1:0);
  if(searchQuery is not null)
  {
   Add(cmd,"$searchQuery",searchQuery);
   Add(cmd,"$phoneDigits",phoneDigits);
  }
  var list=new List<PurchaseLineView>();
  await using var rd=await cmd.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))
  {
   string? S(int i)=>rd.IsDBNull(i)?null:rd.GetString(i);
   list.Add(new PurchaseLineView(S(0)??"",S(1)??"",S(2)??"",S(3)??"",S(4)??"",S(5)??"",S(6)??"",
    S(7)??"",S(8)??"",S(9)??"",S(10)??"",Convert.ToDecimal(rd.GetDouble(11)),Convert.ToDecimal(rd.GetDouble(12)),
    Convert.ToDecimal(rd.GetDouble(13)),Convert.ToDecimal(rd.GetDouble(14)),rd.GetInt64(15)!=0,S(16)??"",S(17),S(18),
    S(19)??"Incomplete",S(20),S(21)??"",S(22))
    {InvoicePreNetSum=Convert.ToDecimal(rd.GetDouble(23)),Notes=S(24),Action=S(25),NphiesPayerCode=S(26)??""});
  }
  return list;
 }
 private static void ValidateDueDate(string? value)
 {
  if(!string.IsNullOrWhiteSpace(value)&&!DateOnly.TryParseExact(value,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   throw new ArgumentException("Due date must use yyyy-MM-dd.",nameof(value));
 }
 private static void Add(SqliteCommand c,string name,object? value)=>c.Parameters.AddWithValue(name,value??DBNull.Value);
}
