namespace InsuranceRefill.Core;
public sealed class ImportValidator(ReferenceCodeRepository references)
{
 public async Task<ImportValidationResult> ValidateAsync(IEnumerable<IncomingSaleRow> sourceRows,bool keepMilk,string? allowedBranch=null,CancellationToken ct=default)
 {
  var master=await references.GetMasterCodesAsync(ct);var milk=await references.GetMilkCodesAsync(ct);
  var accepted=new List<IncomingSaleRow>();var rejected=new Dictionary<string,(string Description,int Count)>(StringComparer.OrdinalIgnoreCase);var acceptedMilk=0;
  foreach(var row in sourceRows)
  {
   var code=CodeNormalizer.Normalize(row.ItemCode);
   if(!string.IsNullOrWhiteSpace(allowedBranch)&&!string.Equals(row.Branch.Trim(),allowedBranch,StringComparison.OrdinalIgnoreCase))
   {const string key="[BRANCH MISMATCH]";var old=rejected.GetValueOrDefault(key,($"Rows outside assigned branch {allowedBranch}",0));rejected[key]=(old.Item1,old.Item2+1);continue;}
   if(code.Length==0)
   {
    const string key="[EMPTY CODE]";var old=rejected.GetValueOrDefault(key,("Missing item code",0));rejected[key]=(old.Item1,old.Item2+1);continue;
   }
   var isMilk=milk.Contains(code);
   if(!master.Contains(code)&&!isMilk)
   {
    var old=rejected.GetValueOrDefault(code,(row.Description,0));rejected[code]=(old.Item1,old.Item2+1);continue;
   }
   if(string.IsNullOrWhiteSpace(row.MembershipId)||string.IsNullOrWhiteSpace(row.Branch)||string.IsNullOrWhiteSpace(row.TrxDate)||string.IsNullOrWhiteSpace(row.TrxTime))
   {
    const string key="[INVALID IDENTITY]";var old=rejected.GetValueOrDefault(key,("Missing membership/branch/date/time",0));rejected[key]=(old.Item1,old.Item2+1);continue;
   }
   if(isMilk&&!keepMilk)continue;
   if(isMilk)acceptedMilk++;accepted.Add(row with{ItemCode=code});
  }
  var rejectedCodes=rejected.Select(x=>new RejectedCode(x.Key,x.Value.Description,x.Value.Count,
   x.Key=="[BRANCH MISMATCH]"?"The transaction belongs to a different branch":x.Key=="[EMPTY CODE]"?"Missing item code":x.Key=="[INVALID IDENTITY]"?"Required transaction identity fields are missing":"Code not found in Master or Milk reference")).ToList();
  return new ImportValidationResult(accepted,rejectedCodes,accepted.Count-acceptedMilk,acceptedMilk);
 }
}
