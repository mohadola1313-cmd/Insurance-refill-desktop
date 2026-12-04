using System.Globalization;
using ClosedXML.Excel;
using InsuranceRefill.Core;
using Microsoft.Data.Sqlite;
using Xunit;
using System.Net;
using System.Text.Json.Nodes;

namespace InsuranceRefill.Core.Tests;

public sealed class RefillCoreTests
{
 [Fact]
 public void ExcelImportReadsNphiesPayerCodeFromWhitespaceNormalizedSourceHeader()
 {
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".xlsx");
  try
  {
   using(var workbook=new XLWorkbook())
   {
    var sheet=workbook.Worksheets.Add("Sales");
    var headers=new[]{"Location","Receipt Number","Trx Month","Trx Date","Trx Time","Membership ID","Loyalty Name","Loyalty Phone","Code","Description","Quantity","Pre-Net Value","Nphies   Payer Code"};
    for(var i=0;i<headers.Length;i++)sheet.Cell(1,i+1).Value=headers[i];
    var values=new[]{"B1","R-1","2026-10","2026-10-01","10:00:00","MEM001","Test Member","0500000000","002","Test item","1","10.00","PAYER-123"};
    for(var i=0;i<values.Length;i++)sheet.Cell(2,i+1).Value=values[i];
    workbook.SaveAs(path);
   }

   var result=new ExcelImportService().ReadWorkbook(path);
   var imported=Assert.Single(result.Rows);
   Assert.Equal("PAYER-123",imported.NphiesPayerCode);
   Assert.Equal("Test item",imported.Description);
  }
  finally{if(File.Exists(path))File.Delete(path);}
 }

 [Fact]
 public void DueDateThresholdsAndKeysMatchApprovedRules()
 {
  var date=new DateOnly(2026,10,1);
  Assert.Equal(date.AddDays(25),RefillRules.CalculateDueDate(date,true,9m,99m).DueDate);
  Assert.Equal(date.AddDays(28),RefillRules.CalculateDueDate(date,true,10m,99m).DueDate);
  Assert.Equal(date.AddDays(28),RefillRules.CalculateDueDate(date,false,0m,1.5m).DueDate);
  Assert.Equal(date.AddDays(56),RefillRules.CalculateDueDate(date,false,0m,1.6m).DueDate);
  Assert.Equal(date.AddDays(56),RefillRules.CalculateDueDate(date,false,0m,2.5m).DueDate);
  Assert.Equal(date.AddDays(84),RefillRules.CalculateDueDate(date,false,0m,2.6m).DueDate);
  Assert.Equal("M1|2026-10-01 10:00:00|B1|002",RefillRules.BuildPurchaseLineKey(" M1 ","2026-10-01 10:00:00"," B1 ","002"));
  Assert.Equal("M1|2026-10-01 10:00:00|B1|002",RefillRules.BuildPurchaseLineKey("M1","2026-10-01 10:00:00","b1","002"));
  Assert.Equal("M1|2026-10-01 10:00:00|B1",RefillRules.BuildInvoiceKey("M1","2026-10-01 10:00:00","B1"));
  Assert.Equal("M1|2026-10-01 10:00:00|B1",RefillRules.BuildInvoiceKey("M1","2026-10-01 10:00:00","b1"));
 }

 [Fact]
 public async Task BranchCloudSnapshotIsolatedAndRestorable()
 {
  var sourcePath=TempDb();var targetPath=TempDb();
  var source=new Database(sourcePath);var target=new Database(targetPath);
  try
  {
   await source.InitializeAsync();await target.InitializeAsync();await SeedReferencesAsync(source);
   var importer=new ImportEngineService(source);
   await importer.ImportAsync(new[]{
    Sale("2026-10-01","002",1m,10m,"branch one") with { Branch="B1",NphiesPayerCode="PAYER-B1" },
    Sale("2026-10-02","002",2m,20m,"branch two") with { Branch="B2" }
   },true);

   await using(var c=await source.OpenAsync())
   {
    var cmd=c.CreateCommand();
    cmd.CommandText="INSERT INTO Users(UserId,PasswordHash,PasswordSalt,Role,Approval,Branch,Contact,CreatedAt,UpdatedAt) VALUES('secret-user','hash','salt','user','approved','B1','','now','now');";
    await cmd.ExecuteNonQueryAsync();
   }

   var sourceCloud=new BranchCloudSnapshotService(source);
   var package=await sourceCloud.CreateSnapshotPackageAsync("B1");
   Assert.True(package.SizeBytes>0);
   Assert.Equal(package.Sha256,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(package.Data)).ToLowerInvariant());

   var targetCloud=new BranchCloudSnapshotService(target);
   await targetCloud.ApplySnapshotPackageAsync("B1",package.Data);
   var emptyOtherBranchBackup=await targetCloud.CreateLocalBackupPackageAsync("B3");
   await Assert.ThrowsAsync<InvalidOperationException>(()=>targetCloud.ApplyLocalBackupPackageAsync("B2",emptyOtherBranchBackup.Data));

   var targetWorkspace=new RefillWorkspaceService(target);
   Assert.Equal(1,(await targetWorkspace.GetSalesDataRangeAsync("B1")).LineCount);
   Assert.Equal(0,(await targetWorkspace.GetSalesDataRangeAsync("B2")).LineCount);
   Assert.Equal("PAYER-B1",Assert.Single(await targetWorkspace.SearchMemberAsync("MEM001","B1")).NphiesPayerCode);

   await using var check=await target.OpenAsync();
   var users=check.CreateCommand();users.CommandText="SELECT COUNT(*) FROM Users;";
   Assert.Equal(0,Convert.ToInt32(await users.ExecuteScalarAsync()));
  }
  finally{DeleteDb(sourcePath);DeleteDb(targetPath);}
 }

 [Fact]
 public async Task ImportTreatsBranchCaseVariantsAsTheSameIdentity()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   await importer.ImportAsync(new[]{Sale("2026-10-01","002",1m,10m,"first transaction")},true);
   var overlap=Sale("2026-10-01","002",2m,20m,"overlapping row") with { Branch="b1" };
   var second=Sale("2026-10-02","002",1m,10m,"second transaction") with { Branch="b1" };
   var result=await importer.ImportAsync(new[]{overlap,second},true);

   Assert.Equal(1,result.InsertedRows);
   Assert.Equal(1,result.UpdatedRows);
   var workspace=new RefillWorkspaceService(db);
   var first=Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-01"),"b1"));
   var latest=Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-02"),"B1"));
   Assert.Equal(2m,first.Quantity);
   Assert.Equal("B1",first.Branch);
   Assert.Equal("B1",latest.Branch);
   Assert.Equal("Complete",first.AutoStatus);
   Assert.Equal("Incomplete",latest.AutoStatus);
   Assert.Single(await workspace.GetBranchesAsync());
   Assert.Equal(2,(await workspace.GetSalesDataRangeAsync("b1")).LineCount);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task ImportMergesLinesCalculatesDueDatesAndPreservesManualOverrides()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var rows=new[]{
    Sale("2026-10-01","001",9m,90m,"milk invoice"),
    Sale("2026-10-02","002",1.5m,15m,"first nonmilk"),
    Sale("2026-10-03","002",1.6m,16m,"second nonmilk"),
    Sale("2026-10-04","002",1m,10m,"duplicate one"),
    Sale("2026-10-04","002",2m,20m,"duplicate two"),
    Sale("2026-10-05","999",1m,10m,"milk-only not in master")
   };
   var importer=new ImportEngineService(db);
   var result=await importer.ImportAsync(rows,true);
   Assert.Equal(6,result.AcceptedRows);
   Assert.Equal(5,result.InsertedRows);
   Assert.Equal(1,result.DuplicateRowsMerged);
   Assert.Equal(0,result.RejectedRows);
   Assert.Equal(0,result.MilkRowsOmitted);

   var workspace=new RefillWorkspaceService(db);
   var milk=await workspace.GetInvoiceLinesAsync(Key("2026-10-01"));
   Assert.Single(milk);Assert.Equal("2026-10-26",milk[0].CalculatedDueDate);
   var first=await workspace.GetInvoiceLinesAsync(Key("2026-10-02"));
   Assert.Equal("2026-10-30",Assert.Single(first).CalculatedDueDate);
   Assert.Equal("Complete",first[0].AutoStatus);
   var second=await workspace.GetInvoiceLinesAsync(Key("2026-10-03"));
   Assert.Equal("2026-11-28",Assert.Single(second).CalculatedDueDate);
   var merged=await workspace.GetInvoiceLinesAsync(Key("2026-10-04"));
   Assert.Single(merged);Assert.Equal(3m,merged[0].Quantity);Assert.Equal(30m,merged[0].PreNetValue);
   Assert.Equal("2026-12-27",merged[0].CalculatedDueDate);Assert.Equal("Incomplete",merged[0].AutoStatus);
   var milkOnly=await workspace.GetInvoiceLinesAsync(Key("2026-10-05"));
   Assert.Single(milkOnly);Assert.True(milkOnly[0].IsMilk);Assert.Equal("2026-10-08",milkOnly[0].CalculatedDueDate);

   await workspace.SetLineStatusAsync(first[0].PurchaseLineKey,"Incomplete","admin");
   await workspace.SetInvoiceDueDateAsync(Key("2026-10-02"),"2027-01-01","admin");
   first=await workspace.GetInvoiceLinesAsync(Key("2026-10-02"));
   Assert.Equal("Complete",first[0].AutoStatus);
   Assert.Equal("Incomplete",first[0].EffectiveStatus);
   Assert.Equal("2027-01-01",first[0].EffectiveDueDate);
   await workspace.ResetInvoiceOverridesAsync(Key("2026-10-02"));
   first=await workspace.GetInvoiceLinesAsync(Key("2026-10-02"));
   Assert.Equal("Complete",first[0].EffectiveStatus);
   Assert.Equal("2026-10-30",first[0].EffectiveDueDate);

   await workspace.SaveFollowUpAsync(Key("2026-10-02"),"Not contacted","Call again","admin");
   var follow=await workspace.GetFollowUpAsync(Key("2026-10-02"));
   Assert.Equal("Not contacted",follow?.Action);Assert.Equal("Call again",follow?.Notes);

   var calendar=await workspace.GetCalendarAsync("2026-10","B1");
   Assert.Contains(calendar,x=>x.DueDate=="2026-10-26");
   Assert.Contains(calendar,x=>x.DueDate=="2026-10-30");
   Assert.Empty(await workspace.GetCalendarAsync("2026-10","B2"));
   Assert.Equal(5,(await workspace.SearchMemberAsync("MEM0","B1")).Count);

   await Assert.ThrowsAsync<InvalidOperationException>(()=>importer.ImportAsync(new[]{Sale("2026-10-01","002",1m,1m,"old")},true));
   var branchReject=await importer.ImportAsync(new[]{Sale("2026-10-06","002",1m,1m,"wrong branch")},true,"B2");Assert.Equal(1,branchReject.RejectedRows);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task InvoiceDueDateCanBeChangedAndResetWithoutClearingOtherFollowUpData()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   await new ImportEngineService(db).ImportAsync(new[]{Sale("2026-10-02","002",1m,10m,"due-date change")},true);
   var workspace=new RefillWorkspaceService(db);var invoiceKey=Key("2026-10-02");
   var line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   await workspace.SetLineStatusAsync(line.PurchaseLineKey,"Complete","admin");
   await workspace.SaveFollowUpAsync(invoiceKey,"Not contacted","Preserve this note","admin");

   await workspace.SetInvoiceDueDateAsync(invoiceKey,"2027-02-15","admin");
   line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   Assert.Equal("2027-02-15",line.EffectiveDueDate);
   Assert.Equal("Complete",line.EffectiveStatus);
   var follow=await workspace.GetFollowUpAsync(invoiceKey);
   Assert.Equal("Not contacted",follow?.Action);
   Assert.Equal("Preserve this note",follow?.Notes);
   Assert.Equal("2027-02-15",follow?.ModifiedDueDate);

   await workspace.SetInvoiceDueDateAsync(invoiceKey,null,"admin");
   line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   Assert.Equal(line.CalculatedDueDate,line.EffectiveDueDate);
   Assert.Equal("Complete",line.EffectiveStatus);
   follow=await workspace.GetFollowUpAsync(invoiceKey);
   Assert.Equal("Not contacted",follow?.Action);
   Assert.Equal("Preserve this note",follow?.Notes);
   Assert.True(string.IsNullOrEmpty(follow?.ModifiedDueDate));
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task MilkReferenceIsIndependentFromMasterDuringPreviewAndImport()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var rows=new[]
   {
    Sale("2026-10-10","001",1m,10m,"milk also in master"),
    Sale("2026-10-11","999",1m,10m,"milk only"),
    Sale("2026-10-12","002",1m,10m,"master only"),
    Sale("2026-10-13","888",1m,10m,"unknown")
   };
   var validator=new ImportValidator(new ReferenceCodeRepository(db));
   var keep=await validator.ValidateAsync(rows,true);
   Assert.Equal(3,keep.AcceptedRows.Count);
   Assert.Equal(1,keep.AcceptedMasterRows);
   Assert.Equal(2,keep.AcceptedMilkRows);
   Assert.Equal(1,keep.RejectedCodes.Sum(x=>x.RowCount));
   var omit=await validator.ValidateAsync(rows,false);
   Assert.Single(omit.AcceptedRows);
   Assert.Equal(1,omit.AcceptedMasterRows);
   Assert.Equal(0,omit.AcceptedMilkRows);
   Assert.Equal(1,omit.RejectedCodes.Sum(x=>x.RowCount));

   var result=await new ImportEngineService(db).ImportAsync(rows,true);
   Assert.Equal(3,result.AcceptedRows);
   Assert.Equal(1,result.RejectedRows);
   Assert.Equal(0,result.MilkRowsOmitted);
   var lines=await new RefillWorkspaceService(db).GetInvoiceLinesAsync(Key("2026-10-11"));
   Assert.True(Assert.Single(lines).IsMilk);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task PreviewAndImportShareExactEligibilityRulesForDatesAndLegacyCodes()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();
    q.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES(' 003 ','legacy spaced master','now'); INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES(' 998 ','legacy spaced milk','now');";
    await q.ExecuteNonQueryAsync();
   }

   var rows=new[]
   {
    Sale("2026-10-10","999",1m,10m,"milk-only accepted"),
    Sale("2026-10-11","003",1m,10m,"legacy master code"),
    Sale("2026-10-12","998",1m,10m,"legacy milk code"),
    Sale("2026-10-13","001",1m,10m,"invalid time") with { TrxTime="not-a-time" },
    Sale("not-a-date","002",1m,10m,"invalid date"),
    Sale("2026-10-14","888",1m,10m,"unknown code")
   };

   var preview=await new ImportValidator(new ReferenceCodeRepository(db)).ValidateAsync(rows,true);
   Assert.Equal(3,preview.AcceptedRows.Count);
   Assert.Equal(3,preview.RejectedCodes.Sum(x=>x.RowCount));
   Assert.Equal(2,preview.AcceptedMilkRows);
   Assert.Equal(1,preview.AcceptedMasterRows);

   var imported=await new ImportEngineService(db).ImportAsync(rows,true);
   Assert.Equal(preview.AcceptedRows.Count,imported.AcceptedRows);
   Assert.Equal(preview.RejectedCodes.Sum(x=>x.RowCount),imported.RejectedRows);
   Assert.Equal(3,imported.InsertedRows);
   Assert.Equal(0,imported.MilkRowsOmitted);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task DisablingKeepMilkOmitsMilkCodesWhetherOrNotTheyExistInMaster()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var rows=new[]
   {
    Sale("2026-10-10","001",1m,10m,"milk in master"),
    Sale("2026-10-11","999",1m,10m,"milk only"),
    Sale("2026-10-12","002",1m,10m,"master only"),
    Sale("2026-10-13","888",1m,10m,"unknown")
   };
   var result=await new ImportEngineService(db).ImportAsync(rows,false);
   Assert.Equal(1,result.AcceptedRows);
   Assert.Equal(1,result.InsertedRows);
   Assert.Equal(1,result.RejectedRows);
   Assert.Equal(2,result.MilkRowsOmitted);
   var workspace=new RefillWorkspaceService(db);
   Assert.Empty(await workspace.GetInvoiceLinesAsync(Key("2026-10-10")));
   Assert.Empty(await workspace.GetInvoiceLinesAsync(Key("2026-10-11")));
   Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-12")));
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task UploadDateValidationIsIndependentForEachBranch()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);var importer=new ImportEngineService(db);
   IncomingSaleRow Row(string branch,string date)=>new("r-"+branch+"-"+date,branch,"Month",date,"10:00:00","Member "+branch,"0500000001","002","Product",1m,10m,"MEM-"+branch,"upload.xlsx");
   await importer.ImportAsync(new[]{Row("B1","2026-10-20"),Row("B2","2026-09-20")},true);
   var accepted=await importer.ImportAsync(new[]{Row("B1","2026-10-21"),Row("B2","2026-09-21")},true);
   Assert.Equal(2,accepted.InsertedRows);
   var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>importer.ImportAsync(new[]{Row("B2","2026-09-20")},true));
   Assert.True(error.Message.Contains("branch B2",StringComparison.OrdinalIgnoreCase));
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task MixedOlderAndNewerRowsAreAcceptedAndOlderMatchingRowsAreOverwritten()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   var oldRow=Sale("2026-09-30","002",1m,10m,"old-row");
   await importer.ImportAsync(new[]{
    oldRow,
    Sale("2026-10-01","002",1m,10m,"latest-stored-row")
   },true);

   // The file contains an older correction and a genuinely newer transaction.
   var result=await importer.ImportAsync(new[]{
    oldRow with { Quantity=2m,PreNetValue=25m,ReceiptNumber="old-row-correction" },
    Sale("2026-10-02","002",1m,15m,"new-row")
   },true);

   Assert.Equal(2,result.AcceptedRows);
   Assert.Equal(1,result.UpdatedRows);
   Assert.Equal(1,result.InsertedRows);
   var workspace=new RefillWorkspaceService(db);
   var corrected=Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-09-30")));
   Assert.Equal(2m,corrected.Quantity);
   Assert.Equal(25m,corrected.PreNetValue);
   Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-02")));

   // A file containing only dates older than the stored maximum remains rejected.
   await Assert.ThrowsAsync<InvalidOperationException>(()=>importer.ImportAsync(new[]{
    oldRow with { Quantity=3m,PreNetValue=30m }
   },true));
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task CalendarCountsDistinctMembershipsEvenWhenTheyShareAPhoneNumber()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var rows=new[]
   {
    new IncomingSaleRow("r1","B1","Oct","2026-10-02","10:00:00","Member One","0500000001","002","Product",1.5m,15m,"MEM001","Q1.xlsx"),
    new IncomingSaleRow("r2","B1","Oct","2026-10-02","10:00:00","Member Two","0500000001","002","Product",1.5m,15m,"MEM002","Q1.xlsx")
   };
   await new ImportEngineService(db).ImportAsync(rows,true);
   var calendar=await new RefillWorkspaceService(db).GetCalendarAsync("2026-10","B1");
   var due=Assert.Single(calendar.Where(x=>x.DueDate=="2026-10-30"));
   Assert.Equal(2,due.CustomerCount);
   Assert.Equal(2,due.IncompleteCustomers);
   Assert.Equal(2,due.InvoiceCount);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task InvoiceCompletesOnlyWhenEveryPurchaseLineIsComplete()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   await importer.ImportAsync(new[]{Sale("2026-10-04","001",1m,10m,"mixed invoice"),Sale("2026-10-04","002",1m,20m,"mixed invoice")},true);
   var workspace=new RefillWorkspaceService(db);var invoice=Key("2026-10-04");
   var lines=await workspace.GetInvoiceLinesAsync(invoice);
   Assert.Equal(2,lines.Count);
   await workspace.SetLineStatusAsync(lines[0].PurchaseLineKey,"Complete","admin");
   lines=await workspace.GetInvoiceLinesAsync(invoice);
   Assert.Contains(lines,x=>x.EffectiveStatus=="Incomplete");
   var calendar=await workspace.GetCalendarAsync("2026-10","B1");
   Assert.Contains(calendar,x=>x.CustomerCount==1&&x.IncompleteCustomers==1);

   // An explicit invoice-level choice overrides the current status of every line.
   await workspace.SetInvoiceStatusAsync(invoice,"Complete","admin");
   lines=await workspace.GetInvoiceLinesAsync(invoice);
   Assert.All(lines,x=>Assert.Equal("Complete",x.EffectiveStatus));
   calendar=await workspace.GetCalendarAsync("2026-10","B1");
   Assert.Contains(calendar,x=>x.CustomerCount==0&&x.IncompleteCustomers==0);

   // A later line-level edit changes that line and the invoice becomes incomplete again.
   await workspace.SetLineStatusAsync(lines[1].PurchaseLineKey,"Incomplete","admin");
   lines=await workspace.GetInvoiceLinesAsync(invoice);
   Assert.Contains(lines,x=>x.EffectiveStatus=="Incomplete");
   calendar=await workspace.GetCalendarAsync("2026-10","B1");
   Assert.Contains(calendar,x=>x.CustomerCount==1&&x.IncompleteCustomers==1);

   await workspace.SetInvoiceStatusAsync(invoice,"Complete","admin");
   lines=await workspace.GetInvoiceLinesAsync(invoice);
   Assert.All(lines,x=>Assert.Equal("Complete",x.EffectiveStatus));
   calendar=await workspace.GetCalendarAsync("2026-10","B1");
   Assert.Contains(calendar,x=>x.CustomerCount==0&&x.IncompleteCustomers==0);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task LegacyInvoiceStatusMigratesToModifiedStatusAndOverridesAutoStatusUntilReset()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   await importer.ImportAsync(new[]{Sale("2026-10-04","002",2m,20m,"sales")},true);
   var invoiceKey=Key("2026-10-04");
   var row=new LegacyFollowUpRow("followup.xlsx",2,"B1","0500000001","2026-12-27","2026-10-04","10:00:00",
    "Test Member","MEM001","Not contacted","Legacy note","2026-10-05T10:00:00","old-user","Complete",
    "2026-10-05T10:00:00","2027-01-05","2026-10-05T10:00:00","");
   var migration=new LegacyFollowUpMigrationService(db);
   var result=await migration.ImportAsync(new[]{row},"followup.xlsx");
   Assert.Equal(1,result.MatchedRows);Assert.Equal(1,result.AppliedStatusOverrides);Assert.Equal(1,result.AppliedDueDateOverrides);

   var workspace=new RefillWorkspaceService(db);
   var line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   Assert.Equal("Incomplete",line.AutoStatus);
   Assert.Equal("Complete",line.ModifiedStatus);
   Assert.Equal("Complete",line.EffectiveStatus);
   Assert.Equal("2027-01-05",line.EffectiveDueDate);
   var follow=await workspace.GetFollowUpAsync(invoiceKey);
   Assert.Equal("Complete",follow?.ModifiedStatus);
   Assert.Equal("Not contacted",follow?.Action);Assert.Equal("Legacy note",follow?.Notes);

   var calendar=await workspace.GetCalendarAsync("2027-01","B1");
   Assert.Contains(calendar,x=>x.CustomerCount==0&&x.IncompleteCustomers==0);
   var analytics=await workspace.GetMonthlyAnalyticsAsync("2027-01","B1");
   Assert.Equal(1,analytics.Total);Assert.Equal(1,analytics.Complete);Assert.Equal(0,analytics.Incomplete);

   await workspace.ResetInvoiceOverridesAsync(invoiceKey);
   line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   Assert.Equal("Incomplete",line.AutoStatus);
   Assert.Null(line.ModifiedStatus);
   Assert.Equal("Incomplete",line.EffectiveStatus);
   Assert.Equal(line.CalculatedDueDate,line.EffectiveDueDate);
   follow=await workspace.GetFollowUpAsync(invoiceKey);
   Assert.Null(follow?.ModifiedStatus);
   Assert.Equal("Not contacted",follow?.Action);Assert.Equal("Legacy note",follow?.Notes);

   var resetMonth=line.CalculatedDueDate[..7];
   calendar=await workspace.GetCalendarAsync(resetMonth,"B1");
   Assert.Contains(calendar,x=>x.CustomerCount==1&&x.IncompleteCustomers==1);
   analytics=await workspace.GetMonthlyAnalyticsAsync(resetMonth,"B1");
   Assert.Equal(1,analytics.Total);Assert.Equal(0,analytics.Complete);Assert.Equal(1,analytics.Incomplete);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task DeletePeriodPreservesFollowUpAndLineOverridesForExactReimportIdentityOnly()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   var workspace=new RefillWorkspaceService(db);
   var original=Sale("2026-10-01","002",1m,10m,"delete-and-reimport");
   await importer.ImportAsync(new[]{original},true);
   var invoiceKey=Key("2026-10-01");
   var line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   var lineKey=line.PurchaseLineKey;

   // Invoice-level values and line-level values coexist; line-level values win.
   await workspace.SetInvoiceStatusAsync(invoiceKey,"Incomplete","admin");
   await workspace.SetInvoiceDueDateAsync(invoiceKey,"2027-01-10","admin");
   await workspace.SetLineStatusAsync(lineKey,"Complete","admin");
   await workspace.SetLineDueDateAsync(lineKey,"2027-02-03","admin");
   await workspace.SaveFollowUpAsync(invoiceKey,"Not contacted","Preserve this note","admin");

   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();
    q.CommandText="INSERT INTO SavedPrescriptions(Id,InvoiceKey,MembershipId,Branch,LoyaltyPhone,LoyaltyName,DueDate,CreatedAt,CreatedBy) VALUES('rx-preserve',$invoice,'MEM001','B1','0500000001','Test Member','2027-02-03','now','admin');";
    q.Parameters.AddWithValue("$invoice",invoiceKey);
    await q.ExecuteNonQueryAsync();
    var detail=c.CreateCommand();
    detail.CommandText="INSERT INTO SavedPrescriptionLines(PrescriptionId,ItemCode,Description,Quantity,PreNetValue) VALUES('rx-preserve','002','Test product',1,10);";
    await detail.ExecuteNonQueryAsync();
   }

   Assert.Equal(1,await workspace.DeletePeriodAsync("2026-10-01","2026-10-01","B1"));
   Assert.Empty(await workspace.GetInvoiceLinesAsync(invoiceKey));
   var preservedFollow=await workspace.GetFollowUpAsync(invoiceKey);
   Assert.Equal("Incomplete",preservedFollow?.ModifiedStatus);
   Assert.Equal("2027-01-10",preservedFollow?.ModifiedDueDate);
   Assert.Equal("Not contacted",preservedFollow?.Action);
   Assert.Equal("Preserve this note",preservedFollow?.Notes);
   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();q.CommandText="SELECT COUNT(*) FROM PurchaseLineOverrides WHERE PurchaseLineKey=$key;";
    q.Parameters.AddWithValue("$key",lineKey);
    Assert.Equal(1L,Convert.ToInt64(await q.ExecuteScalarAsync()));
    var rx=c.CreateCommand();rx.CommandText="SELECT COUNT(*) FROM SavedPrescriptions WHERE Id='rx-preserve';";
    Assert.Equal(1L,Convert.ToInt64(await rx.ExecuteScalarAsync()));
    var rxLines=c.CreateCommand();rxLines.CommandText="SELECT COUNT(*) FROM SavedPrescriptionLines WHERE PrescriptionId='rx-preserve';";
    Assert.Equal(1L,Convert.ToInt64(await rxLines.ExecuteScalarAsync()));
   }

   await importer.ImportAsync(new[]{original with { ReceiptNumber="reimport-same-identity" }},true);
   line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   Assert.Equal(lineKey,line.PurchaseLineKey);
   Assert.Equal("Complete",line.EffectiveStatus);
   Assert.Equal("2027-02-03",line.EffectiveDueDate);
   preservedFollow=await workspace.GetFollowUpAsync(invoiceKey);
   Assert.Equal("Incomplete",preservedFollow?.ModifiedStatus);
   Assert.Equal("2027-01-10",preservedFollow?.ModifiedDueDate);
   Assert.Equal("Not contacted",preservedFollow?.Action);
   Assert.Equal("Preserve this note",preservedFollow?.Notes);

   // A different membership identity must not inherit the orphaned line or invoice overrides.
   Assert.Equal(1,await workspace.DeletePeriodAsync("2026-10-01","2026-10-01","B1"));
   var differentMember=original with { MembershipId="MEM002", ReceiptNumber="different-identity" };
   await importer.ImportAsync(new[]{differentMember},true);
   var differentInvoice=RefillRules.BuildInvoiceKey("MEM002","2026-10-01 10:00:00","B1");
   var differentLine=Assert.Single(await workspace.GetInvoiceLinesAsync(differentInvoice));
   Assert.NotEqual(lineKey,differentLine.PurchaseLineKey);
   Assert.Equal("Incomplete",differentLine.EffectiveStatus);
   Assert.Equal(differentLine.CalculatedDueDate,differentLine.EffectiveDueDate);
   var differentFollow=await workspace.GetFollowUpAsync(differentInvoice);
   Assert.Null(differentFollow?.ModifiedStatus);
   Assert.Null(differentFollow?.ModifiedDueDate);
   Assert.Null(differentFollow?.Action);
   Assert.Null(differentFollow?.Notes);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task AuthApprovalAndDatabaseBackupRestoreWork()
 {
  var path=TempDb();var backup=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();var auth=new AuthService(db);
   await auth.CreateInitialAdminAsync("admin","SafePass123","SafePass123","");
   await auth.RegisterBranchAsync("B1","BranchPass123","BranchPass123","contact");
   await Assert.ThrowsAsync<InvalidOperationException>(()=>auth.LoginAsync("B1","BranchPass123"));
   var admin=await auth.LoginAsync("admin","SafePass123");Assert.Equal("admin",admin.Role);
   await auth.SetApprovalAsync("B1",true);
   var branch=await auth.LoginAsync("B1","BranchPass123");Assert.Equal("B1",branch.Branch);
   await Assert.ThrowsAsync<InvalidOperationException>(()=>auth.LoginAsync("B1","wrong"));

   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();q.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('001','test',$at);";
    q.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));await q.ExecuteNonQueryAsync();
   }
   await db.BackupToAsync(backup);
   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();q.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('002','extra',$at);";
    q.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));await q.ExecuteNonQueryAsync();
   }
   await db.RestoreFromAsync(backup);
   await using(var c=await db.OpenAsync())
   {var q=c.CreateCommand();q.CommandText="SELECT COUNT(*) FROM MasterCodes;";Assert.Equal(1L,Convert.ToInt64(await q.ExecuteScalarAsync()));}
  }
  finally{DeleteDb(path);DeleteDb(backup);}
 }

 [Fact]
 public async Task IntegratedAdminReferencesAndCustomerCardWorkflowPreserveDataTogether()
 {
  var path=TempDb();var db=new Database(path);
  var masterFile=Path.Combine(Path.GetTempPath(),$"Master-{Guid.NewGuid():N}.xlsx");
  var milkFile=Path.Combine(Path.GetTempPath(),$"Milk-{Guid.NewGuid():N}.xlsx");
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);

   // Simulate the local Admin workbook workflow: read, compare, and commit Master.
   using(var workbook=new XLWorkbook())
   {
    var sheet=workbook.AddWorksheet("Master");
    sheet.Cell(1,1).Value="Item Code";sheet.Cell(2,1).Value="002";sheet.Cell(3,1).Value="003";
    workbook.SaveAs(masterFile);
   }
   using(var workbook=new XLWorkbook())
   {
    var sheet=workbook.AddWorksheet("Milk");
    sheet.Cell(1,1).Value="Milk Codes";sheet.Cell(2,1).Value="00888";
    sheet.Cell(2,2).Value="IGNORE-COLUMN-B";
    workbook.SaveAs(milkFile);
   }

   var reader=new MasterWorkbookReader();
   var masterManager=new MasterManagerService(db);
   var milkManager=new MilkManagerService(db);
   var incomingMaster=reader.Read(masterFile);
   var masterDiff=await masterManager.CompareAsync(incomingMaster);
   Assert.Equal(1,masterDiff.AddedCount);
   Assert.Equal(1,masterDiff.RemovedCount);
   await masterManager.CommitAsync(incomingMaster,masterFile);

   var incomingMilk=reader.Read(milkFile);
   Assert.Equal(new[]{"00888"},incomingMilk.Select(x=>x.Code).ToArray());
   var milkTotal=await milkManager.ReplaceAsync(incomingMilk,milkFile,preserveExisting:true);
   Assert.Equal(3,milkTotal);
   Assert.Equal(new[]{"001","00888","999"},(await milkManager.GetCurrentAsync()).Select(x=>x.Code).ToArray());

   // Import a mixed set using the newly saved Master and independent Milk references.
   var importer=new ImportEngineService(db);
   var imported=await importer.ImportAsync(new[]
   {
    Sale("2026-10-01","003",1m,10m,"master after refresh"),
    Sale("2026-10-02","00888",1m,20m,"milk-only after refresh"),
    Sale("2026-10-03","001",1m,30m,"milk retained"),
    Sale("2026-10-04","002",1m,40m,"master retained")
   },true);
   Assert.True(imported.AcceptedRows==4,$"Accepted {imported.AcceptedRows}; rejected: {string.Join(" | ",imported.RejectedCodes.Select(x=>$"{x.Code}: {x.RowCount} ({x.Reason})"))}");
   Assert.Equal(4,imported.InsertedRows);
   Assert.Equal(0,imported.RejectedRows);

   var workspace=new RefillWorkspaceService(db);
   var masterInvoice=Key("2026-10-01");
   var milkInvoice=Key("2026-10-02");
   var masterLine=Assert.Single(await workspace.GetInvoiceLinesAsync(masterInvoice));
   var milkLine=Assert.Single(await workspace.GetInvoiceLinesAsync(milkInvoice));
   Assert.False(masterLine.IsMilk);
   Assert.True(milkLine.IsMilk);

   // Exercise both card status actions, then change/reset the invoice due date.
   await workspace.SetInvoiceStatusAsync(masterInvoice,"Complete","admin");
   masterLine=Assert.Single(await workspace.GetInvoiceLinesAsync(masterInvoice));
   Assert.Equal("Complete",masterLine.EffectiveStatus);
   await workspace.SetInvoiceStatusAsync(masterInvoice,"Incomplete","admin");
   masterLine=Assert.Single(await workspace.GetInvoiceLinesAsync(masterInvoice));
   Assert.Equal("Incomplete",masterLine.EffectiveStatus);
   await workspace.SetInvoiceStatusAsync(masterInvoice,"Complete","admin");

   await workspace.SetInvoiceStatusAsync(milkInvoice,"Incomplete","admin");
   await workspace.SaveFollowUpAsync(milkInvoice,"Not contacted","Keep this note through all refreshes","admin");
   await workspace.SetInvoiceDueDateAsync(milkInvoice,"2027-01-15","admin");
   milkLine=Assert.Single(await workspace.GetInvoiceLinesAsync(milkInvoice));
   Assert.Equal("2027-01-15",milkLine.EffectiveDueDate);
   Assert.Equal("Incomplete",milkLine.EffectiveStatus);

   // A later local Master refresh must not erase existing sales, card status, or Follow Up.
   await masterManager.CommitAsync(new[]{new MasterCode("003","Updated product")},"master-second-refresh.xlsx");
   Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-04")));
   milkLine=Assert.Single(await workspace.GetInvoiceLinesAsync(milkInvoice));
   Assert.Equal("2027-01-15",milkLine.EffectiveDueDate);
   Assert.Equal("Incomplete",milkLine.EffectiveStatus);
   var follow=await workspace.GetFollowUpAsync(milkInvoice);
   Assert.Equal("Not contacted",follow?.Action);
   Assert.Equal("Keep this note through all refreshes",follow?.Notes);

   await workspace.SetInvoiceDueDateAsync(milkInvoice,null,"admin");
   milkLine=Assert.Single(await workspace.GetInvoiceLinesAsync(milkInvoice));
   Assert.Equal(milkLine.CalculatedDueDate,milkLine.EffectiveDueDate);
   Assert.Equal("Incomplete",milkLine.EffectiveStatus);
   follow=await workspace.GetFollowUpAsync(milkInvoice);
   Assert.Equal("Not contacted",follow?.Action);
   Assert.Equal("Keep this note through all refreshes",follow?.Notes);

   var calendar=await workspace.GetCalendarAsync("2026-10","B1");
   Assert.Contains(calendar,x=>x.DueDate==masterLine.CalculatedDueDate&&x.CustomerCount==0&&x.IncompleteCustomers==0);
   Assert.Contains(calendar,x=>x.DueDate==milkLine.CalculatedDueDate&&x.CustomerCount==1&&x.IncompleteCustomers==1);
   Assert.Equal(3,await milkManager.GetCountAsync());

   // Simulate central publish, branch download, and atomic local application without live Firebase credentials.
   using var http=new HttpClient(new InMemoryFirestoreHandler());
   var firebase=new FirebaseRestClient(new FirebaseDesktopOptions("test-project","test-api-key"),http);
   var sync=new CentralReferenceSyncService(firebase);
   var publishedVersion=await sync.PublishAsync(
    await masterManager.GetCurrentAsync(),await milkManager.GetCurrentAsync(),"test-id-token","admin");
   var downloaded=await sync.DownloadCurrentAsync("test-id-token");
   Assert.NotNull(downloaded);
   Assert.Equal(publishedVersion,downloaded!.Version);
   Assert.Equal(new[]{"003"},downloaded.Master.Select(x=>x.Code).ToArray());
   Assert.Equal(new[]{"001","00888","999"},downloaded.Milk.Select(x=>x.Code).ToArray());
   await sync.ApplyToLocalAsync(db,downloaded);
   Assert.Equal(publishedVersion,await CentralReferenceSyncService.GetLocalVersionAsync(db));

   // Applying a central reference must not erase sales, customer-card status, due-date data, or Follow Up.
   milkLine=Assert.Single(await workspace.GetInvoiceLinesAsync(milkInvoice));
   Assert.Equal("Incomplete",milkLine.EffectiveStatus);
   Assert.Equal(milkLine.CalculatedDueDate,milkLine.EffectiveDueDate);
   follow=await workspace.GetFollowUpAsync(milkInvoice);
   Assert.Equal("Not contacted",follow?.Action);
   Assert.Equal("Keep this note through all refreshes",follow?.Notes);
   Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-04")));
   Assert.Equal(3,await milkManager.GetCountAsync());
  }
  finally
  {
   DeleteDb(path);
   try{File.Delete(masterFile);}catch{}
   try{File.Delete(milkFile);}catch{}
  }
 }

 [Fact]
 public async Task MasterRefreshPreservesSalesAndFollowUpWhileReplacingReferenceCodes()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var invoiceKey=Key("2026-10-02");
   await new ImportEngineService(db).ImportAsync(new[]{Sale("2026-10-02","002",1m,10m,"master refresh")},true);
   var workspace=new RefillWorkspaceService(db);
   await workspace.SetLineStatusAsync(Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey)).PurchaseLineKey,"Complete","admin");
   await workspace.SaveFollowUpAsync(invoiceKey,"Contacted with no answer","Keep this note","admin");

   var result=await new MasterManagerService(db).CommitAsync(new[]{
    new MasterCode("002","Updated product"),new MasterCode("003","New product")
   },"master-update.xlsx");

   Assert.Equal(1,result.Added);
   Assert.Equal(1,result.Removed);
   Assert.Equal(2,result.TotalCodes);
   Assert.Equal(new[]{"002","003"},(await new MasterManagerService(db).GetCurrentAsync()).Select(x=>x.Code).ToArray());
   var line=Assert.Single(await workspace.GetInvoiceLinesAsync(invoiceKey));
   Assert.Equal("Complete",line.EffectiveStatus);
   Assert.Equal("Contacted with no answer",line.Action);
   Assert.Equal("Keep this note",line.Notes);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task MasterComparisonNormalizesLegacyCodesBeforeBuildingComparisonMap()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();
   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();
    q.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('abc','lower','now'),(' ABC ','spaced','now');";
    await q.ExecuteNonQueryAsync();
   }
   var diff=await new MasterManagerService(db).CompareAsync(new[]{new MasterCode("ABC")});
   Assert.Equal(0,diff.AddedCount);
   Assert.Equal(0,diff.RemovedCount);
   Assert.Single(diff.Unchanged);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task EmptyMasterRefreshIsRejectedWithoutDeletingCurrentCodes()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   await Assert.ThrowsAsync<InvalidOperationException>(()=>new MasterManagerService(db).CommitAsync(Array.Empty<MasterCode>(),"empty.xlsx"));
   Assert.Equal(new[]{"001","002"},(await new MasterManagerService(db).GetCurrentAsync()).Select(x=>x.Code).ToArray());
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task DueDateRulesAreFixedInTheApplicationAndCannotBeChangedByReferenceSync()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   await new ImportEngineService(db).ImportAsync(new[]
   {
    Sale("2026-10-01","001",5m,50m,"fixed milk rule"),
    Sale("2026-10-02","002",1.5m,15m,"fixed nonmilk rule")
   },true);
   var workspace=new RefillWorkspaceService(db);
   Assert.Equal("2026-10-15",Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-01"))).CalculatedDueDate);
   Assert.Equal("2026-10-30",Assert.Single(await workspace.GetInvoiceLinesAsync(Key("2026-10-02"))).CalculatedDueDate);
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task MilkCodePresenceOverridesNormalDueDateRuleForMixedInvoice()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   await new ImportEngineService(db).ImportAsync(new[]{
    Sale("2026-10-10","001",1m,10m,"mixed"),
    Sale("2026-10-10","002",100m,1000m,"mixed")
   },true);
   var lines=await new RefillWorkspaceService(db).GetInvoiceLinesAsync(Key("2026-10-10"));
   Assert.Equal(2,lines.Count);
   Assert.All(lines,x=>Assert.Equal("2026-10-13",x.CalculatedDueDate));
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task MilkCodesCanBePreservedAndMergedWhenRequested()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();
   var milk=new MilkManagerService(db);
   await milk.ReplaceAsync(new[]{new MasterCode("001","Milk A")}, "milk-a.xlsx");
   var merged=await milk.ReplaceAsync(new[]{new MasterCode("002","Milk B")}, "milk-b.xlsx", preserveExisting:true);
   Assert.Equal(2,merged);
   Assert.Equal(2,await milk.GetCountAsync());
   var replaced=await milk.ReplaceAsync(new[]{new MasterCode("003","Milk C")}, "milk-c.xlsx");
   Assert.Equal(1,replaced);
   Assert.Equal(1,await milk.GetCountAsync());
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public void MilkWorkbookReaderPreservesLeadingZeroCodesAndReadsOnlyColumnA()
 {
  var path=Path.Combine(Path.GetTempPath(),$"Milk-{Guid.NewGuid():N}.xlsx");
  try
  {
   using(var workbook=new XLWorkbook())
   {
    var sheet=workbook.AddWorksheet("Milk");
    sheet.Cell(1,1).Value="Milk Codes";
    sheet.Cell(2,1).Value="001234";
    sheet.Cell(3,1).Value=" 000056 ";
    sheet.Cell(4,1).Value="001234";
    sheet.Cell(2,2).Value="NOT-A-MILK-CODE";
    workbook.SaveAs(path);
   }
   var codes=new MasterWorkbookReader().Read(path).Select(x=>x.Code).ToArray();
   Assert.Equal(new[]{"000056","001234"},codes);
  }
  finally{try{File.Delete(path);}catch{}}
 }

 [Theory]
 [InlineData("", "empty response body")]
 [InlineData("<html><body>Sign in</body></html>", "HTML page instead of JSON")]
 [InlineData("{invalid-json", "not valid JSON")]
 public async Task InvalidCentralSyncResponsePreservesExistingLocalReferences(string responseBody,string expectedError)
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();
   await using(var c=await db.OpenAsync())
   {
    var seed=c.CreateCommand();
    seed.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('LOCAL-M','Local Master','now'); INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('LOCAL-L','Local Milk','now');";
    await seed.ExecuteNonQueryAsync();
   }
   using var http=new HttpClient(new StaticResponseHandler(HttpStatusCode.OK,responseBody));
   var firebase=new FirebaseRestClient(new FirebaseDesktopOptions("test-project","test-api-key"),http);
   var sync=new CentralReferenceSyncService(firebase);
   var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>sync.DownloadCurrentAsync("test-token"));
   Assert.Contains(expectedError,error.Message,StringComparison.OrdinalIgnoreCase);
   var repository=new ReferenceCodeRepository(db);
   var master=await repository.GetMasterCodesAsync();
   var milk=await repository.GetMilkCodesAsync();
   Assert.Equal(new[]{"LOCAL-M"},master.OrderBy(x=>x).ToArray());
   Assert.Equal(new[]{"LOCAL-L"},milk.OrderBy(x=>x).ToArray());
  }
  finally{DeleteDb(path);}
 }

 [Theory]
 [InlineData("")]
 [InlineData("<html>proxy login</html>")]
 [InlineData("{broken")]
 public async Task FirestoreCollectionReadRejectsEmptyOrNonJsonBodies(string responseBody)
 {
  using var http=new HttpClient(new StaticResponseHandler(HttpStatusCode.OK,responseBody));
  var firebase=new FirebaseRestClient(new FirebaseDesktopOptions("test-project","test-api-key"),http);
  var signInError=await Assert.ThrowsAsync<InvalidOperationException>(()=>firebase.SignInAsync("test@example.com","password"));
  Assert.Contains("Firebase sign-in",signInError.Message,StringComparison.OrdinalIgnoreCase);
  var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>firebase.ListDocumentsAsync("desktopPortalReleases/test/masterChunks","test-token"));
  Assert.Contains("Firestore collection read",error.Message,StringComparison.OrdinalIgnoreCase);
 }

 [Fact]
 public async Task CentralReferenceNetworkFailureKeepsLocalReferences()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();
   await using(var c=await db.OpenAsync())
   {
    var seed=c.CreateCommand();
    seed.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('LOCAL-M','Local Master','now'); INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('LOCAL-L','Local Milk','now');";
    await seed.ExecuteNonQueryAsync();
   }
   using var http=new HttpClient(new ThrowingResponseHandler());
   var firebase=new FirebaseRestClient(new FirebaseDesktopOptions("test-project","test-api-key"),http);
   var sync=new CentralReferenceSyncService(firebase);
   var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>sync.DownloadCurrentAsync("test-token"));
   Assert.Contains("could not reach Firebase",error.Message,StringComparison.OrdinalIgnoreCase);
   var repository=new ReferenceCodeRepository(db);
   Assert.Equal(new[]{"LOCAL-M"},(await repository.GetMasterCodesAsync()).OrderBy(x=>x).ToArray());
   Assert.Equal(new[]{"LOCAL-L"},(await repository.GetMilkCodesAsync()).OrderBy(x=>x).ToArray());
  }
  finally{DeleteDb(path);}
 }

 private sealed class ThrowingResponseHandler:HttpMessageHandler
 {
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>
   Task.FromException<HttpResponseMessage>(new HttpRequestException("Simulated offline connection."));
 }

 private sealed class StaticResponseHandler(HttpStatusCode status,string body):HttpMessageHandler
 {
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>
   Task.FromResult(new HttpResponseMessage(status){Content=new StringContent(body,System.Text.Encoding.UTF8,"text/plain")});
 }

 private sealed class InMemoryFirestoreHandler : HttpMessageHandler
 {
  private readonly Dictionary<string,JsonObject> _documents=new(StringComparer.Ordinal);
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
  {
   const string marker="/documents/";
   var absolutePath=request.RequestUri?.AbsolutePath??"";
   var markerIndex=absolutePath.IndexOf(marker,StringComparison.Ordinal);
   if(markerIndex<0)return new HttpResponseMessage(HttpStatusCode.BadRequest);
   var path=Uri.UnescapeDataString(absolutePath[(markerIndex+marker.Length)..]);

   if(request.Method==HttpMethod.Patch)
   {
    var body=await request.Content!.ReadAsStringAsync(cancellationToken);
    var fields=JsonNode.Parse(body)?["fields"]?.AsObject()??new JsonObject();
    _documents[path]=(JsonObject)fields.DeepClone();
    return JsonResponse(HttpStatusCode.OK,new JsonObject{["name"]=DocumentName(path)});
   }

   if(request.Method==HttpMethod.Get)
   {
    if(_documents.TryGetValue(path,out var fields))
     return JsonResponse(HttpStatusCode.OK,new JsonObject{["fields"]=fields.DeepClone()});
    var prefix=path+"/";
    var children=_documents.Where(x=>x.Key.StartsWith(prefix,StringComparison.Ordinal)&&
     !x.Key[prefix.Length..].Contains("/",StringComparison.Ordinal)).ToList();
    if(children.Count>0)
    {
     var docs=new JsonArray();
     foreach(var child in children)
      docs.Add(new JsonObject{["name"]=DocumentName(child.Key),["fields"]=child.Value.DeepClone()});
     return JsonResponse(HttpStatusCode.OK,new JsonObject{["documents"]=docs});
    }
    return new HttpResponseMessage(HttpStatusCode.NotFound){Content=new StringContent("{}")};
   }
   return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
  }

  private static string DocumentName(string path)=>
   "projects/test-project/databases/(default)/documents/"+path;

  private static HttpResponseMessage JsonResponse(HttpStatusCode status,JsonObject body)=>new()
  {
   StatusCode=status,
   Content=new StringContent(body.ToJsonString(),System.Text.Encoding.UTF8,"application/json")
  };
 }

 [Fact]
 public async Task MedicalDocumentDeletionRequiresApprovedUserAndMatchingBranch()
 {
  var dbPath=TempDb();var db=new Database(dbPath);
  var source=Path.Combine(Path.GetTempPath(),$"medical-{Guid.NewGuid():N}.pdf");string? storedPath=null;string? branchStoredPath=null;
  try
  {
   await db.InitializeAsync();
   var auth=new AuthService(db);
   await auth.CreateInitialAdminAsync("admin01","Admin123!","Admin123!","");
   await auth.CreateBranchUserAsync("B1","Branch123!","");
   await auth.CreateBranchUserAsync("B2","Branch123!","");
   await auth.RegisterBranchAsync("B3","Branch123!","Branch123!","");
   await File.WriteAllTextAsync(source,"medical document test payload");
   var service=new MedicalDocumentsService(db);
   var doc=await service.UploadLocalAsync(source,"MEM-100","B2","Prescription","admin01",null);storedPath=doc.LocalFilePath;

   await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
    service.GetDocumentForDeletionAsync(doc.DocumentId,"B2","MEM-100","B1"));
   await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
    service.GetDocumentForDeletionAsync(doc.DocumentId,"B2","MEM-100","unknown-user"));
   await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
    service.GetDocumentForDeletionAsync(doc.DocumentId,"B2","MEM-100","B3"));
   await Assert.ThrowsAsync<InvalidOperationException>(()=>
    service.GetDocumentForDeletionAsync(doc.DocumentId,"B2","WRONG-MEMBER","admin01"));

   var verified=await service.GetDocumentForDeletionAsync(doc.DocumentId,"B2","MEM-100","admin01");
   Assert.Equal(doc.DocumentId,verified.DocumentId);
   await service.DeleteLocalAsync(doc.DocumentId,"B2","MEM-100","admin01");
   Assert.Empty(await service.SearchForMemberAsync("MEM-100","B2"));
   Assert.False(File.Exists(doc.LocalFilePath));
   var branchDoc=await service.UploadLocalAsync(source,"MEM-101","B1","Prescription","admin01",null);branchStoredPath=branchDoc.LocalFilePath;
   await service.DeleteLocalAsync(branchDoc.DocumentId,"B1","MEM-101","B1");
   Assert.Empty(await service.SearchForMemberAsync("MEM-101","B1"));
  }
  finally
  {
   try{File.Delete(source);}catch{}
   if(storedPath is not null)try{File.Delete(storedPath);}catch{}
   if(branchStoredPath is not null)try{File.Delete(branchStoredPath);}catch{}
   DeleteDb(dbPath);
  }
 }

 [Fact]
 public async Task PendingMedicalUploadsAreRestrictedToRequestedBranch()
 {
  var dbPath=TempDb();var db=new Database(dbPath);
  var source=Path.Combine(Path.GetTempPath(),$"medical-{Guid.NewGuid():N}.pdf");var storedPaths=new List<string>();
  try
  {
   await db.InitializeAsync();
   var auth=new AuthService(db);
   await auth.CreateInitialAdminAsync("admin01","Admin123!","Admin123!","");
   var service=new MedicalDocumentsService(db);
   await File.WriteAllTextAsync(source,"branch scoped upload");
   storedPaths.Add((await service.UploadLocalAsync(source,"MEM-100","B1","Prescription","admin01",null)).LocalFilePath);
   storedPaths.Add((await service.UploadLocalAsync(source,"MEM-200","B2","Prescription","admin01",null)).LocalFilePath);
   var branchOne=await service.GetPendingUploadsAsync("B1");
   var branchTwo=await service.GetPendingUploadsAsync("B2");
   Assert.Single(branchOne);
   Assert.Single(branchTwo);
   Assert.All(branchOne,doc=>Assert.Equal("B1",doc.Branch));
   Assert.All(branchTwo,doc=>Assert.Equal("B2",doc.Branch));
  }
  finally
  {
   try{File.Delete(source);}catch{}
   foreach(var storedPath in storedPaths)try{File.Delete(storedPath);}catch{}
   DeleteDb(dbPath);
  }
 }

 private static IncomingSaleRow Sale(string date,string code,decimal qty,decimal net,string receipt)=>
  new(receipt,"B1","Oct",date,"10:00:00","Test Member","0500000001",code,"Test product",qty,net,"MEM001","Q1.xlsx");
 private static string Key(string date)=>RefillRules.BuildInvoiceKey("MEM001",$"{date} 10:00:00","B1");
 private static async Task SeedReferencesAsync(Database db)
 {
  await using var c=await db.OpenAsync();var q=c.CreateCommand();
  q.CommandText="""
   INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('001','milk','now'),('002','product','now');
   INSERT INTO MilkCodes(Code,Description,UpdatedAt) VALUES('001','milk','now'),('999','unauthorized milk','now');
   """;
  await q.ExecuteNonQueryAsync();
 }
 private static string TempDb()=>Path.Combine(Path.GetTempPath(),$"InsuranceRefill-{Guid.NewGuid():N}.db");
 private static void DeleteDb(string path){foreach(var suffix in new[]{"","-wal","-shm"})try{File.Delete(path+suffix);}catch{}}

 [Fact]
 public void ExploreSnapshotUsesPurchaseLineKeyAndAppliesInvoiceAndLineChanges()
 {
  PurchaseLineView Make(string key,string invoice,string item)=>new(
   key,invoice,"MEM001","B1","2026-10-01 10:00:00","2026-10-01","10:00:00",
   "Test Member","0500000001",item,"Test product",1m,10m,1m,10m,false,
   "2026-10-29",null,null,"Incomplete",null,"now",null)
   {InvoicePreNetSum=10m};
  var one=Make("line-1","invoice-1","002");
  var two=Make("line-2","invoice-1","003");
  var other=Make("line-3","invoice-2","004");
  var cache=new ExploreSnapshot();
  cache.Replace(new[]{one,two,other});
  cache.Merge(new[]{one with {Notes="Saved note",Action="Not contacted"}});
  Assert.Equal(3,cache.Count);
  Assert.Single(cache.Rows.Where(x=>x.PurchaseLineKey=="line-1"));
  cache.UpdateInvoiceStatus("invoice-1","Complete");
  cache.UpdateInvoiceDueDate("invoice-1","2027-01-15");
  cache.UpdateFollowUp("invoice-1","Not contacted","Saved note");
  cache.UpdateLineStatus("line-1","Incomplete");
  cache.UpdateLineDueDate("line-1","2027-02-20");
  var changed=Assert.Single(cache.GetInvoiceLines("invoice-1").Where(x=>x.PurchaseLineKey=="line-1"));
  Assert.Equal("Incomplete",changed.EffectiveStatus);
  Assert.Equal("2027-02-20",changed.EffectiveDueDate);
  Assert.Equal("Saved note",changed.Notes);
  Assert.Equal("Not contacted",changed.Action);
  Assert.Equal("Incomplete",Assert.Single(cache.GetInvoiceLines("invoice-2")).EffectiveStatus);
  cache.ResetLineStatus("line-1");
  cache.ResetLineDueDate("line-1");
  cache.ResetInvoiceOverrides("invoice-1");
  changed=Assert.Single(cache.GetInvoiceLines("invoice-1").Where(x=>x.PurchaseLineKey=="line-1"));
  Assert.Equal("Incomplete",changed.EffectiveStatus);
  Assert.Equal("2026-10-29",changed.EffectiveDueDate);
  Assert.Equal("Saved note",changed.Notes);
  Assert.Equal("Not contacted",changed.Action);
 }

 [Fact]
 public async Task DueExploreSnapshotLoadsAllLinesForInvoicesWithAnyLineDueOnSelectedDay()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   var invoiceKey=Key("2026-10-01");
   await importer.ImportAsync(new[]{
    Sale("2026-10-01","002",1m,10m,"snapshot-standard"),
    Sale("2026-10-01","001",1m,10m,"snapshot-milk")
   },true);
   var workspace=new RefillWorkspaceService(db);
   var invoice=await workspace.GetInvoiceLinesAsync(invoiceKey);
   Assert.Equal(2,invoice.Count);
   var standard=Assert.Single(invoice.Where(line=>line.ItemCode=="002"));
   var milk=Assert.Single(invoice.Where(line=>line.ItemCode=="001"));
   await workspace.SetLineDueDateAsync(milk.PurchaseLineKey,"2027-01-01","admin");

   var dueLines=await workspace.GetDueLinesAsync(standard.CalculatedDueDate);
   var snapshot=await workspace.GetDueExploreSnapshotAsync(standard.CalculatedDueDate);
   Assert.Single(dueLines);
   Assert.Equal(2,snapshot.Count);
   Assert.Contains(snapshot,line=>line.PurchaseLineKey==standard.PurchaseLineKey);
   Assert.Contains(snapshot,line=>line.PurchaseLineKey==milk.PurchaseLineKey);
   Assert.Equal("2027-01-01",snapshot.Single(line=>line.PurchaseLineKey==milk.PurchaseLineKey).EffectiveDueDate);
  }
  finally{DeleteDb(path);}
  }

 [Fact]
 public async Task DueExploreSnapshotSupportsInclusiveDateRangeAndRetainsNphiesPayerCode()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   var importer=new ImportEngineService(db);
   await importer.ImportAsync(new[]{
    Sale("2026-10-01","002",1m,10m,"range-day-one") with { NphiesPayerCode="PAYER-01" },
    Sale("2026-10-02","002",1m,10m,"range-day-two") with { NphiesPayerCode="PAYER-02" }
   },true);
   var workspace=new RefillWorkspaceService(db);
   var period=await workspace.GetDueExplorePeriodSnapshotAsync("2026-10-29","2026-10-30");
   Assert.Equal(2,period.Count);
   Assert.Contains(period,line=>line.EffectiveDueDate=="2026-10-29"&&line.NphiesPayerCode=="PAYER-01");
   Assert.Contains(period,line=>line.EffectiveDueDate=="2026-10-30"&&line.NphiesPayerCode=="PAYER-02");
   await Assert.ThrowsAsync<ArgumentException>(()=>workspace.GetDueExplorePeriodSnapshotAsync("2026-10-30","2026-10-29"));
  }
  finally{DeleteDb(path);}
 }

 [Fact]
 public async Task MemberSearchFiltersInsideSqliteAndPreservesAllOriginalMatchingRules()
 {
  var path=TempDb();var db=new Database(path);
  try
  {
   await db.InitializeAsync();await SeedReferencesAsync(db);
   await using(var c=await db.OpenAsync())
   {
    var q=c.CreateCommand();
    q.CommandText="INSERT INTO MasterCodes(Code,Description,UpdatedAt) VALUES('ABC12345','Search code','now'),('BULK123','Bulk search code','now');";
    await q.ExecuteNonQueryAsync();
   }

   var importer=new ImportEngineService(db);
   await importer.ImportAsync(new[]
   {
    Sale("2026-10-01","002",1m,10m,"search-member") with { MembershipId="Member-Alpha",LoyaltyPhone="050-123-4567" },
    Sale("2026-10-02","ABC12345",1m,10m,"search-item") with { MembershipId="Member-Beta",LoyaltyPhone="+20 (100) 555-7788" },
    Sale("2026-10-03","002",1m,10m,"search-other-branch") with { MembershipId="Member-Gamma",LoyaltyPhone="010 000 4321",Branch="B2" }
   },true);

   var workspace=new RefillWorkspaceService(db);
   var member=Assert.Single(await workspace.SearchMemberAsync("mBeR-a","B1"));
   Assert.Equal("Member-Alpha",member.MembershipId);

   var item=Assert.Single(await workspace.SearchMemberAsync("bc12","B1"));
   Assert.Equal("ABC12345",item.ItemCode);

   var phone=Assert.Single(await workspace.SearchMemberAsync("000-555-7788","B1"));
   Assert.Equal("Member-Beta",phone.MembershipId);

   Assert.Empty(await workspace.SearchMemberAsync("Member-Gamma","B1"));
   Assert.Equal("Member-Gamma",Assert.Single(await workspace.SearchMemberAsync("Member-Gamma","B2")).MembershipId);
   await Assert.ThrowsAsync<ArgumentException>(()=>workspace.SearchMemberAsync("abc","B1"));

   var bulk=Enumerable.Range(1,51).Select(i=>
    Sale("2026-10-04","BULK123",1m,10m,$"bulk-{i:D2}") with
    {
     MembershipId=$"BULK-MEMBER-{i:D2}",
     LoyaltyPhone=$"050000{i:D4}"
    }).ToArray();
   await importer.ImportAsync(bulk,true);
   await Assert.ThrowsAsync<InvalidOperationException>(()=>workspace.SearchMemberAsync("BULK","B1"));
  }
  finally{DeleteDb(path);}
 }
}
