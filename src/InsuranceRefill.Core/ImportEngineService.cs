using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed record ImportEngineResult(int SourceRows,int AcceptedRows,int InsertedRows,int UpdatedRows,
    int DuplicateRowsMerged,int RejectedRows,int MilkRowsOmitted,IReadOnlyList<RejectedCode> RejectedCodes,
    DateTimeOffset ImportedAt);

public sealed record StoredPurchaseLine(string PurchaseLineKey,string InvoiceKey,string MembershipId,string FullTrxTime,
    string Branch,string ItemCode,string Description,decimal Quantity,decimal PreNetValue,string ReceiptNumber,
    string TrxMonth,string TrxDate,string TrxTime,string LoyaltyName,string LoyaltyPhone,string SourceFile,bool IsMilk,
    string AutoStatus="Incomplete");

public sealed class ImportEngineService(Database database)
{
 public async Task<ImportEngineResult> ImportAsync(IEnumerable<IncomingSaleRow> input,bool keepMilk,string? allowedBranch=null,CancellationToken ct=default)
 {
  var rows=input.ToList();
  if(rows.Count==0)throw new InvalidOperationException("There are no parsed sales rows to import.");
  await using var c=await database.OpenAsync(ct);
  await using var tx=(SqliteTransaction)await c.BeginTransactionAsync(ct);
  var master=await ReadCodesAsync(c,tx,"MasterCodes",ct);
  if(master.Count==0)throw new InvalidOperationException("Master File is empty. Load Master before importing sales.");
  var milk=await ReadCodesAsync(c,tx,"MilkCodes",ct);
  var ruleSettings=await ReadRuleSettingsAsync(c,tx,ct);
  if(milk.Count==0)throw new InvalidOperationException("Milk reference is not loaded. Load it before importing so milk products are classified correctly.");

  var rejected=new Dictionary<string,(string Description,int Count)>(StringComparer.OrdinalIgnoreCase);
  var valid=new List<StoredPurchaseLine>();var omittedMilk=0;
  foreach(var row in rows)
  {
   var code=CodeNormalizer.Normalize(row.ItemCode);
   if(!string.IsNullOrWhiteSpace(allowedBranch)&&!string.Equals(row.Branch.Trim(),allowedBranch,StringComparison.OrdinalIgnoreCase))
   {const string key="[BRANCH MISMATCH]";var old=rejected.GetValueOrDefault(key,($"Rows outside assigned branch {allowedBranch}",0));rejected[key]=(old.Item1,old.Item2+1);continue;}
   if(code.Length==0)
   {const string key="[EMPTY CODE]";var old=rejected.GetValueOrDefault(key,("Missing item code",0));rejected[key]=(old.Item1,old.Item2+1);continue;}
   var isMilk=milk.Contains(code);
   if(!master.Contains(code)&&!isMilk)
   {var old=rejected.GetValueOrDefault(code,(row.Description,0));rejected[code]=(old.Item1,old.Item2+1);continue;}
   if(isMilk&&!keepMilk){omittedMilk++;continue;}
   if(string.IsNullOrWhiteSpace(row.MembershipId)||string.IsNullOrWhiteSpace(row.Branch)||
      string.IsNullOrWhiteSpace(row.TrxDate)||string.IsNullOrWhiteSpace(row.TrxTime)||
      !DateOnly.TryParse(row.TrxDate,CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
   {const string key="[INVALID IDENTITY]";var old=rejected.GetValueOrDefault(key,("Missing or invalid membership/branch/date/time",0));rejected[key]=(old.Item1,old.Item2+1);continue;}
   var fullTime=BuildFullTrxTime(row.TrxDate,row.TrxTime);
   var invoiceKey=RefillRules.BuildInvoiceKey(row.MembershipId,fullTime,row.Branch);
   var lineKey=RefillRules.BuildPurchaseLineKey(row.MembershipId,fullTime,row.Branch,code);
   valid.Add(new StoredPurchaseLine(lineKey,invoiceKey,row.MembershipId.Trim(),fullTime,row.Branch.Trim().ToUpperInvariant(),code,
    row.Description,row.Quantity,row.PreNetValue,row.ReceiptNumber,row.TrxMonth,row.TrxDate,row.TrxTime,
    row.LoyaltyName,row.LoyaltyPhone,row.SourceFile,isMilk));
  }

  foreach(var branchGroup in valid.GroupBy(x=>x.Branch,StringComparer.OrdinalIgnoreCase))
  {
   var latest=await ReadLatestDateAsync(c,tx,branchGroup.Key,ct);
   var incomingLatest=branchGroup.Select(x=>x.TrxDate).OrderByDescending(x=>x,StringComparer.Ordinal).FirstOrDefault();
   if(latest is not null&&incomingLatest is not null&&string.CompareOrdinal(incomingLatest,latest)<=0)
    throw new InvalidOperationException($"Upload refused for branch {branchGroup.Key}: its latest stored transaction date is {latest}; the newest date in this upload is {incomingLatest}. Upload must contain a newer transaction date for this branch.");
  }

  var merged=valid.GroupBy(x=>x.PurchaseLineKey,StringComparer.Ordinal).Select(g=>g.Aggregate((a,b)=>a with
   {Quantity=a.Quantity+b.Quantity,PreNetValue=a.PreNetValue+b.PreNetValue})).ToList();
  var affectedInvoices=merged.Select(x=>x.InvoiceKey).Distinct(StringComparer.Ordinal).ToList();
  var inserted=0;var updated=0;var now=DateTimeOffset.UtcNow.ToString("O");
  foreach(var line in merged)
  {
   var exists=c.CreateCommand();exists.Transaction=tx;exists.CommandText="SELECT 1 FROM PurchaseLines WHERE PurchaseLineKey=$key;";
   exists.Parameters.AddWithValue("$key",line.PurchaseLineKey);var isExisting=await exists.ExecuteScalarAsync(ct)is not null;
   var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText="""
    INSERT INTO PurchaseLines(PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Description,Quantity,
     PreNetValue,ReceiptNumber,TrxMonth,TrxDate,TrxTime,LoyaltyName,LoyaltyPhone,SourceFile,IsMilk,PayloadJson,UpdatedAt,AutoStatus)
    VALUES($key,$invoice,$member,$fulltime,$branch,$code,$description,$qty,$net,$receipt,$month,$date,$time,$name,$phone,$source,$milk,$json,$at,'Incomplete')
    ON CONFLICT(PurchaseLineKey) DO UPDATE SET InvoiceKey=excluded.InvoiceKey,MembershipId=excluded.MembershipId,
     FullTrxTime=excluded.FullTrxTime,Branch=excluded.Branch,ItemCode=excluded.ItemCode,Description=excluded.Description,
     Quantity=excluded.Quantity,PreNetValue=excluded.PreNetValue,ReceiptNumber=excluded.ReceiptNumber,TrxMonth=excluded.TrxMonth,
     TrxDate=excluded.TrxDate,TrxTime=excluded.TrxTime,LoyaltyName=excluded.LoyaltyName,LoyaltyPhone=excluded.LoyaltyPhone,
     SourceFile=excluded.SourceFile,IsMilk=excluded.IsMilk,PayloadJson=excluded.PayloadJson,UpdatedAt=excluded.UpdatedAt;
    """;
   Add(cmd,"$key",line.PurchaseLineKey);Add(cmd,"$invoice",line.InvoiceKey);Add(cmd,"$member",line.MembershipId);
   Add(cmd,"$fulltime",line.FullTrxTime);Add(cmd,"$branch",line.Branch);Add(cmd,"$code",line.ItemCode);
   Add(cmd,"$description",line.Description);Add(cmd,"$qty",(double)line.Quantity);Add(cmd,"$net",(double)line.PreNetValue);
   Add(cmd,"$receipt",line.ReceiptNumber);Add(cmd,"$month",line.TrxMonth);Add(cmd,"$date",line.TrxDate);
   Add(cmd,"$time",line.TrxTime);Add(cmd,"$name",line.LoyaltyName);Add(cmd,"$phone",line.LoyaltyPhone);
   Add(cmd,"$source",line.SourceFile);Add(cmd,"$milk",line.IsMilk?1:0);Add(cmd,"$json",JsonSerializer.Serialize(line));Add(cmd,"$at",now);
   await cmd.ExecuteNonQueryAsync(ct);if(isExisting)updated++;else inserted++;
  }

  foreach(var invoiceKey in affectedInvoices)
   await RecalculateInvoiceAsync(c,tx,invoiceKey,now,ruleSettings,ct);

  // Automatic completion is generated on upload only. Manual Modified Status remains in the override table
  // and always takes precedence when the effective status is displayed.
  var completion=c.CreateCommand();completion.Transaction=tx;completion.CommandText="""
   UPDATE PurchaseLines AS old SET AutoStatus='Complete'
   WHERE EXISTS(SELECT 1 FROM PurchaseLines AS newer
    WHERE newer.MembershipId=old.MembershipId AND newer.Branch=old.Branch COLLATE NOCASE AND newer.ItemCode=old.ItemCode
      AND newer.FullTrxTime>old.FullTrxTime);
   """;
  await completion.ExecuteNonQueryAsync(ct);
  var invoiceStatuses=c.CreateCommand();invoiceStatuses.Transaction=tx;
  invoiceStatuses.CommandText="""
   UPDATE FollowUp SET AutoStatus=CASE WHEN NOT EXISTS(
    SELECT 1 FROM PurchaseLines p WHERE p.InvoiceKey=FollowUp.InvoiceKey AND p.AutoStatus!='Complete'
   ) THEN 'Complete' ELSE 'Incomplete' END
   WHERE EXISTS(SELECT 1 FROM PurchaseLines p WHERE p.InvoiceKey=FollowUp.InvoiceKey);
   """;
  await invoiceStatuses.ExecuteNonQueryAsync(ct);

  var rejectedList=rejected.Select(x=>new RejectedCode(x.Key,x.Value.Description,x.Value.Count,
   x.Key=="[BRANCH MISMATCH]"?"The transaction belongs to a different branch":x.Key=="[EMPTY CODE]"?"Missing item code":x.Key=="[INVALID IDENTITY]"?"Required transaction identity fields are missing or invalid":"Code not found in Master or Milk reference")).ToList();
  var log=c.CreateCommand();log.Transaction=tx;
  log.CommandText="INSERT INTO ImportRuns(StartedAt,SourceFiles,AcceptedRows,RejectedRows,InsertedRows,UpdatedRows,DuplicateRowsMerged,MilkRowsOmitted) VALUES($at,$files,$accepted,$rejected,$inserted,$updated,$duplicates,$milk);";
  Add(log,"$at",now);Add(log,"$files",string.Join(" | ",rows.Select(x=>x.SourceFile).Distinct()));
  Add(log,"$accepted",valid.Count);Add(log,"$rejected",rejectedList.Sum(x=>x.RowCount));Add(log,"$inserted",inserted);Add(log,"$updated",updated);Add(log,"$duplicates",valid.Count-merged.Count);Add(log,"$milk",omittedMilk);
  await log.ExecuteNonQueryAsync(ct);
  await tx.CommitAsync(ct);
  return new ImportEngineResult(rows.Count,valid.Count,inserted,updated,valid.Count-merged.Count,
   rejectedList.Sum(x=>x.RowCount),omittedMilk,rejectedList,DateTimeOffset.Parse(now,CultureInfo.InvariantCulture));
 }

 private static async Task<RefillRuleSettings> ReadRuleSettingsAsync(SqliteConnection c,SqliteTransaction tx,CancellationToken ct)
 {
  var q=c.CreateCommand();q.Transaction=tx;
  q.CommandText="SELECT MilkQuantityThreshold,MilkThresholdDays,MilkMultiplier,NonMilkLowMaximum,NonMilkMidMaximum,NonMilkLowDays,NonMilkMidDays,NonMilkHighDays FROM RefillRuleSettings WHERE Id=1;";
  await using var rd=await q.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct))return RefillRuleSettings.Default;
  return new RefillRuleSettings(Convert.ToDecimal(rd.GetDouble(0)),rd.GetInt32(1),Convert.ToDecimal(rd.GetDouble(2)),
   Convert.ToDecimal(rd.GetDouble(3)),Convert.ToDecimal(rd.GetDouble(4)),rd.GetInt32(5),rd.GetInt32(6),rd.GetInt32(7));
 }

 private static async Task RecalculateInvoiceAsync(SqliteConnection c,SqliteTransaction tx,string invoiceKey,string now,RefillRuleSettings ruleSettings,CancellationToken ct)
 {
  var q=c.CreateCommand();q.Transaction=tx;
  q.CommandText="SELECT PurchaseLineKey,MembershipId,Branch,TrxDate,Quantity,PreNetValue,IsMilk,LoyaltyPhone FROM PurchaseLines WHERE InvoiceKey=$invoice;";
  Add(q,"$invoice",invoiceKey);
  var lines=new List<(string Key,string Member,string Branch,string Date,decimal Qty,decimal Net,bool Milk,string Phone)>();
  await using(var rd=await q.ExecuteReaderAsync(ct))
   while(await rd.ReadAsync(ct))lines.Add((rd.GetString(0),rd.GetString(1),rd.GetString(2),rd.GetString(3),
    Convert.ToDecimal(rd.GetDouble(4)),Convert.ToDecimal(rd.GetDouble(5)),rd.GetInt64(6)!=0,rd.IsDBNull(7)?"":rd.GetString(7)));
  if(lines.Count==0)return;
  var totalQty=lines.Sum(x=>x.Qty);var average=totalQty/lines.Count;var totalNet=lines.Sum(x=>x.Net);
  var hasMilk=lines.Any(x=>x.Milk);var milkQty=lines.Where(x=>x.Milk).Sum(x=>x.Qty);
  if(!DateOnly.TryParse(lines[0].Date,CultureInfo.InvariantCulture,DateTimeStyles.None,out var trxDate))
   throw new InvalidOperationException($"Invalid transaction date for invoice {invoiceKey}.");
  var due=lines.All(x=>string.IsNullOrWhiteSpace(x.Phone))?"":RefillRules.CalculateDueDate(trxDate,hasMilk,milkQty,average,ruleSettings).DueDate.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
  foreach(var line in lines)
  {
   var update=c.CreateCommand();update.Transaction=tx;
   update.CommandText="UPDATE PurchaseLines SET AverageQuantity=$avg,NetValueSum=$net,CalculatedDueDate=$due,UpdatedAt=$at WHERE PurchaseLineKey=$key;";
   Add(update,"$avg",(double)average);Add(update,"$net",(double)totalNet);Add(update,"$due",due);Add(update,"$at",now);Add(update,"$key",line.Key);
   await update.ExecuteNonQueryAsync(ct);
  }
  var first=lines[0];
  var meta=c.CreateCommand();meta.Transaction=tx;
  meta.CommandText="""
   INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,AutoStatus)
   SELECT $key,$key,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,'Incomplete'
   FROM PurchaseLines WHERE InvoiceKey=$key ORDER BY CASE WHEN LoyaltyPhone<>'' THEN 0 ELSE 1 END LIMIT 1
   ON CONFLICT(FollowUpKey) DO UPDATE SET InvoiceKey=excluded.InvoiceKey,Branch=excluded.Branch,
    LoyaltyPhone=excluded.LoyaltyPhone,MembershipId=excluded.MembershipId,TrxDate=excluded.TrxDate,
    TrxTime=excluded.TrxTime,LoyaltyName=excluded.LoyaltyName;
   """;
  Add(meta,"$key",invoiceKey);await meta.ExecuteNonQueryAsync(ct);
 }

 private static async Task<HashSet<string>> ReadCodesAsync(SqliteConnection c,SqliteTransaction tx,string table,CancellationToken ct)
 {
  var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=$"SELECT Code FROM {table};";
  var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);await using var rd=await cmd.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))result.Add(CodeNormalizer.Normalize(rd.GetString(0)));return result;
 }
 private static async Task<string?> ReadLatestDateAsync(SqliteConnection c,SqliteTransaction tx,string branch,CancellationToken ct)
 {
  var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT MAX(TrxDate) FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE;";
  cmd.Parameters.AddWithValue("$branch",branch);return (await cmd.ExecuteScalarAsync(ct))?.ToString() is {Length:>0} value?value:null;
 }
 private static string BuildFullTrxTime(string date,string time)
 {
  if(DateTime.TryParse($"{date} {time}",CultureInfo.InvariantCulture,DateTimeStyles.None,out var dt))
   return dt.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture);
  throw new InvalidOperationException($"Invalid transaction date/time: {date} {time}");
 }
 private static void Add(SqliteCommand command,string name,object value)=>command.Parameters.AddWithValue(name,value??DBNull.Value);
}
