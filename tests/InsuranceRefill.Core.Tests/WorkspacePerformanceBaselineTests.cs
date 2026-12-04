using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace InsuranceRefill.Core.Tests;

/// <summary>
/// Diagnostic-only baseline. It uses synthetic rows in a temporary SQLite database,
/// reports elapsed times, and deliberately has no timing thresholds so CI remains stable.
/// </summary>
public sealed class WorkspacePerformanceBaselineTests(ITestOutputHelper output)
{
 [Fact]
 public async Task ReportWorkspaceBaselineAtFiveThousandSyntheticPurchaseLines()
 {
  const int invoiceCount=1000;
  const int linesPerInvoice=5;
  const int totalLines=invoiceCount*linesPerInvoice;
  var path=Path.Combine(Path.GetTempPath(),$"InsuranceRefill-Perf-{Guid.NewGuid():N}.db");
  var database=new Database(path);
  try
  {
   await database.InitializeAsync();
   await SeedAsync(database,invoiceCount,linesPerInvoice);

   var workspace=new RefillWorkspaceService(database);
   await ReportQueryPlanAsync(database,"Branch latest-date lookup",
    "SELECT MAX(TrxDate) FROM PurchaseLines WHERE Branch=$branch COLLATE NOCASE;",output);
   await ReportQueryPlanAsync(database,"Invoice Follow Up join",
    "SELECT p.PurchaseLineKey FROM PurchaseLines p LEFT JOIN FollowUp f ON f.InvoiceKey=p.InvoiceKey WHERE p.InvoiceKey=$invoice;",output);
   var measurements=new List<(string Name,long Milliseconds,int Rows)>();

   async Task Measure(string name,Func<Task<int>> operation)
   {
    var timer=Stopwatch.StartNew();
    var rows=await operation();
    timer.Stop();
    measurements.Add((name,timer.ElapsedMilliseconds,rows));
   }

   await Measure("Calendar 2026-10",async()=>(await workspace.GetCalendarAsync("2026-10","B1")).Count);
   await Measure("Explore snapshot 2026-10-15",async()=>(await workspace.GetDueExploreSnapshotAsync("2026-10-15","B1")).Count);
   await Measure("Due lines 2026-10-15",async()=>(await workspace.GetDueLinesAsync("2026-10-15",null,null,"B1")).Count);
   await Measure("Member search MEM00001",async()=>(await workspace.SearchMemberAsync("MEM00001","B1")).Count);
   await Measure("Save Follow Up",async()=>
   {
    await workspace.SaveFollowUpAsync("INV-00001","Not contacted","Performance baseline note","benchmark");
    return 1;
   });
   await Measure("Set one line status",async()=>
   {
    await workspace.SetLineStatusAsync("LINE-00001-01","Complete","benchmark");
    return 1;
   });
   await Measure("Set invoice status",async()=>
   {
    await workspace.SetInvoiceStatusAsync("INV-00002","Complete","benchmark");
    return 1;
   });

   output.WriteLine($"Synthetic dataset: {totalLines:N0} PurchaseLines, {invoiceCount:N0} invoices, {linesPerInvoice} lines/invoice.");
   foreach(var item in measurements)
    output.WriteLine($"{item.Name}: {item.Milliseconds:N0} ms; returned/affected rows: {item.Rows:N0}.");
  }
  finally
  {
   foreach(var suffix in new[]{"","-wal","-shm"})
    try{File.Delete(path+suffix);}catch{}
  }
 }

 private static async Task ReportQueryPlanAsync(Database database,string name,string sql,ITestOutputHelper output)
 {
  await using var connection=await database.OpenAsync();
  var command=connection.CreateCommand();command.CommandText="EXPLAIN QUERY PLAN "+sql;
  if(name=="Branch latest-date lookup")command.Parameters.AddWithValue("$branch","B1");
  else command.Parameters.AddWithValue("$invoice","INV-00001");
  await using var reader=await command.ExecuteReaderAsync();
  while(await reader.ReadAsync())output.WriteLine($"Query plan [{name}]: {reader.GetString(3)}");
 }

 private static async Task SeedAsync(Database database,int invoiceCount,int linesPerInvoice)
 {
  await using var connection=await database.OpenAsync();
  await using var transaction=(SqliteTransaction)await connection.BeginTransactionAsync();
  var command=connection.CreateCommand();command.Transaction=transaction;
  command.CommandText="""
   INSERT INTO PurchaseLines(
    PurchaseLineKey,InvoiceKey,MembershipId,FullTrxTime,Branch,ItemCode,Description,Quantity,
    PreNetValue,ReceiptNumber,TrxMonth,TrxDate,TrxTime,LoyaltyName,LoyaltyPhone,SourceFile,
    IsMilk,AverageQuantity,NetValueSum,CalculatedDueDate,PayloadJson,UpdatedAt,AutoStatus)
   VALUES($line,$invoice,$member,$fullTime,'B1',$item,'Synthetic product',1,10,$receipt,'Oct',$date,$time,
    'Synthetic customer','0500000000','performance-baseline.xlsx',0,1,50,$due,'{}','2026-10-01T00:00:00Z','Incomplete');
   """;
  var lineParam=command.Parameters.Add("$line",SqliteType.Text);
  var invoiceParam=command.Parameters.Add("$invoice",SqliteType.Text);
  var memberParam=command.Parameters.Add("$member",SqliteType.Text);
  var fullTimeParam=command.Parameters.Add("$fullTime",SqliteType.Text);
  var itemParam=command.Parameters.Add("$item",SqliteType.Text);
  var receiptParam=command.Parameters.Add("$receipt",SqliteType.Text);
  var dateParam=command.Parameters.Add("$date",SqliteType.Text);
  var timeParam=command.Parameters.Add("$time",SqliteType.Text);
  var dueParam=command.Parameters.Add("$due",SqliteType.Text);
  for(var invoice=1;invoice<=invoiceCount;invoice++)
  {
   var invoiceKey=$"INV-{invoice:D5}";
   var member=$"MEM{invoice:D5}";
   var date=new DateOnly(2026,10,1).AddDays((invoice-1)%28);
   var dateText=date.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
   var timeText=$"{(invoice-1)%24:D2}:00:00";
   var dueText=$"2026-10-{((invoice-1)%28)+1:D2}";
   for(var line=1;line<=linesPerInvoice;line++)
   {
    lineParam.Value=$"LINE-{invoice:D5}-{line:D2}";
    invoiceParam.Value=invoiceKey;memberParam.Value=member;
    fullTimeParam.Value=$"{dateText} {timeText}";
    itemParam.Value=$"{line+1:D3}";receiptParam.Value=$"R-{invoice:D5}";
    dateParam.Value=dateText;timeParam.Value=timeText;dueParam.Value=dueText;
    await command.ExecuteNonQueryAsync();
   }
  }

  var follow=connection.CreateCommand();follow.Transaction=transaction;
  follow.CommandText="""
   INSERT INTO FollowUp(FollowUpKey,InvoiceKey,Branch,LoyaltyPhone,MembershipId,TrxDate,TrxTime,LoyaltyName,Action,Notes)
   SELECT InvoiceKey,InvoiceKey,'B1','0500000000',MembershipId,TrxDate,TrxTime,LoyaltyName,'Not contacted','Synthetic note'
   FROM PurchaseLines WHERE InvoiceKey LIKE 'INV-%' GROUP BY InvoiceKey HAVING CAST(substr(InvoiceKey,5) AS INTEGER)%10=0;
   """;
  await follow.ExecuteNonQueryAsync();
  await transaction.CommitAsync();
 }
}
