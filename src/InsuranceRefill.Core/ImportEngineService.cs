using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace InsuranceRefill.Core;
public sealed record ImportEngineResult(int SourceRows,int AcceptedRows,int InsertedRows,int UpdatedRows,int DuplicateRowsMerged,int RejectedRows,int MilkRowsOmitted,IReadOnlyList<RejectedCode> RejectedCodes,DateTimeOffset ImportedAt);
public sealed record StoredPurchaseLine(string PurchaseLineKey,string MembershipId,string FullTrxTime,string Branch,string ItemCode,string Description,decimal Quantity,decimal PreNetValue,string ReceiptNumber,string TrxMonth,string TrxDate,string TrxTime,string LoyaltyName,string LoyaltyPhone,string SourceFile,string AutoStatus="Incomplete");
public sealed class ImportEngineService(Database database)
{
 public async Task<ImportEngineResult> ImportAsync(IEnumerable<IncomingSaleRow> input,bool keepMilk,CancellationToken ct=default)
 {
  var rows=input.ToList();if(rows.Count==0)throw new InvalidOperationException("There are no parsed sales rows to import.");
  await using var connection=await database.OpenAsync(ct);await using var transaction=await connection.BeginTransactionAsync(ct);var tx=(SqliteTransaction)transaction;
  var master=await ReadCodesAsync(connection,tx,"MasterCodes",ct);if(master.Count==0)throw new InvalidOperationException("Master File is empty. Load Master before importing sales.");
  var milk=await ReadCodesAsync(connection,tx,"MilkCodes",ct);if(milk.Count==0)throw new InvalidOperationException("Milk reference is not loaded. Load it before importing so milk products are classified correctly.");
  var rejected=new Dictionary<string,(string Description,int Count)>(StringComparer.OrdinalIgnoreCase);var omittedMilk=0;var valid=new List<StoredPurchaseLine>();
  foreach(var row in rows){
   var code=CodeNormalizer.Normalize(row.ItemCode);
   if(code.Length==0||!master.Contains(code)){var key=code.Length==0?"[EMPTY CODE]":code;var old=rejected.GetValueOrDefault(key,(row.Description,0));rejected[key]=(old.Item1,old.Item2+1);continue;}
   if(milk.Contains(code)&&!keepMilk){omittedMilk++;continue;}
   if(string.IsNullOrWhiteSpace(row.MembershipId)||string.IsNullOrWhiteSpace(row.Branch)||string.IsNullOrWhiteSpace(row.TrxDate)||string.IsNullOrWhiteSpace(row.TrxTime)){
    const string key="[INVALID IDENTITY]";var old=rejected.GetValueOrDefault(key,("Missing membership/branch/date/time",0));rejected[key]=(old.Item1,old.Item2+1);continue;}
   var fullTime=BuildFullTrxTime(row.TrxDate,row.TrxTime);
   valid.Add(new StoredPurchaseLine(RefillRules.BuildPurchaseLineKey(row.MembershipId,fullTime,row.Branch,code),row.MembershipId.Trim(),fullTime,row.Branch.Trim(),code,row.Description,row.Quantity,row.PreNetValue,row.ReceiptNumber,row.TrxMonth,row.TrxDate,row.TrxTime,row.LoyaltyName,row.LoyaltyPhone,row.SourceFile));
  }
  var newest=await ReadNewestTransactionAsync(connection,tx,ct);var incomingOldest=valid.Select(x=>ParseTime(x.FullTrxTime)).Where(x=>x.HasValue).Select(x=>x!.Value).DefaultIfEmpty(DateTime.MinValue).Min();
  if(newest.HasValue&&incomingOldest!=DateTime.MinValue&&incomingOldest.Date<newest.Value.Date)throw new InvalidOperationException($"Older upload refused. Stored latest transaction date is {newest.Value:yyyy-MM-dd}; incoming data starts at {incomingOldest:yyyy-MM-dd}.");
  var merged=valid.GroupBy(x=>x.PurchaseLineKey,StringComparer.Ordinal).Select(g=>g.Aggregate((a,b)=>a with{Quantity=a.Quantity+b.Quantity,PreNetValue=a.PreNetValue+b.PreNetValue})).ToList();
  var inserted=0;var updated=0;var now=DateTimeOffset.UtcNow.ToString("O");
  foreach(var line in merged){
   var exists=connection.CreateCommand();exists.Transaction=tx;exists.CommandText="SELECT 1 FROM PurchaseLines WHERE PurchaseLineKey=$key;";exists.Parameters.AddWithValue("$key",line.PurchaseLineKey);var isExisting=await exists.ExecuteScalarAsync(ct)is not null;
   var cmd=connection.CreateCommand();cmd.Transaction=tx;cmd.CommandText="""
   INSERT INTO PurchaseLines(PurchaseLineKey,MembershipId,FullTrxTime,Branch,ItemCode,Quantity,PayloadJson,UpdatedAt,AutoStatus)
   VALUES($key,$member,$time,$branch,$code,$qty,$json,$at,'Incomplete')
   ON CONFLICT(PurchaseLineKey) DO UPDATE SET Quantity=excluded.Quantity,PayloadJson=excluded.PayloadJson,UpdatedAt=excluded.UpdatedAt;
   """;
   cmd.Parameters.AddWithValue("$key",line.PurchaseLineKey);cmd.Parameters.AddWithValue("$member",line.MembershipId);cmd.Parameters.AddWithValue("$time",line.FullTrxTime);cmd.Parameters.AddWithValue("$branch",line.Branch);cmd.Parameters.AddWithValue("$code",line.ItemCode);cmd.Parameters.AddWithValue("$qty",(double)line.Quantity);cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(line));cmd.Parameters.AddWithValue("$at",now);await cmd.ExecuteNonQueryAsync(ct);if(isExisting)updated++;else inserted++;
  }
  var completion=connection.CreateCommand();completion.Transaction=tx;completion.CommandText="""
  UPDATE PurchaseLines AS old SET AutoStatus='Complete' WHERE EXISTS(SELECT 1 FROM PurchaseLines AS newer
  WHERE newer.MembershipId=old.MembershipId AND newer.Branch=old.Branch AND newer.ItemCode=old.ItemCode AND newer.FullTrxTime>old.FullTrxTime);
  """;await completion.ExecuteNonQueryAsync(ct);
  var rejectedList=rejected.Select(x=>new RejectedCode(x.Key,x.Value.Description,x.Value.Count,x.Key=="[EMPTY CODE]"?"Missing item code":x.Key=="[INVALID IDENTITY]"?"Required transaction identity fields are missing":"Code not found in Master File")).ToList();
  var run=connection.CreateCommand();run.Transaction=tx;run.CommandText="INSERT INTO ImportRuns(StartedAt,SourceFiles,AcceptedRows,RejectedRows) VALUES($at,$files,$accepted,$rejected);";run.Parameters.AddWithValue("$at",now);run.Parameters.AddWithValue("$files",string.Join(" | ",rows.Select(x=>x.SourceFile).Distinct()));run.Parameters.AddWithValue("$accepted",merged.Count);run.Parameters.AddWithValue("$rejected",rejectedList.Sum(x=>x.RowCount));await run.ExecuteNonQueryAsync(ct);await transaction.CommitAsync(ct);
  return new ImportEngineResult(rows.Count,merged.Count,inserted,updated,valid.Count-merged.Count,rejectedList.Sum(x=>x.RowCount),omittedMilk,rejectedList,DateTimeOffset.Parse(now,CultureInfo.InvariantCulture));
 }
 private static async Task<HashSet<string>> ReadCodesAsync(SqliteConnection c,SqliteTransaction t,string table,CancellationToken ct){var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandText=$"SELECT Code FROM {table};";var set=new HashSet<string>(StringComparer.OrdinalIgnoreCase);await using var reader=await cmd.ExecuteReaderAsync(ct);while(await reader.ReadAsync(ct))set.Add(CodeNormalizer.Normalize(reader.GetString(0)));return set;}
 private static async Task<DateTime?> ReadNewestTransactionAsync(SqliteConnection c,SqliteTransaction t,CancellationToken ct){var cmd=c.CreateCommand();cmd.Transaction=t;cmd.CommandText="SELECT MAX(FullTrxTime) FROM PurchaseLines;";var value=(await cmd.ExecuteScalarAsync(ct))?.ToString();return value is null?null:ParseTime(value);}
 private static string BuildFullTrxTime(string date,string time)=>DateTime.TryParse($"{date} {time}",CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out var dt)?dt.ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture):$"{date.Trim()} {time.Trim()}";
 private static DateTime? ParseTime(string value)=>DateTime.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out var dt)?dt:null;
}
