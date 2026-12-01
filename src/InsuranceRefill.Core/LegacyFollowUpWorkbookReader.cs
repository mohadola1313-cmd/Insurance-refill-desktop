using ClosedXML.Excel;
using System.Globalization;

namespace InsuranceRefill.Core;

public sealed class LegacyFollowUpWorkbookReader
{
 private static readonly string[] Required=["Branch","Loyalty Phone","Trx Date","Trx Time"];
 public IReadOnlyList<LegacyFollowUpRow> Read(string path)
 {
  if(!File.Exists(path))throw new FileNotFoundException("Legacy Follow Up workbook was not found.",path);
  using var workbook=new XLWorkbook(path);
  var sheet=workbook.Worksheets.FirstOrDefault()??throw new InvalidDataException("The workbook contains no worksheet.");
  var header=sheet.FirstRowUsed()??throw new InvalidDataException("The Follow Up worksheet is empty.");
  var map=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
  foreach(var cell in header.CellsUsed())
  {
   var name=NormalizeHeader(cell.GetString());if(name.Length>0&&!map.ContainsKey(name))map[name]=cell.Address.ColumnNumber;
  }
  var missing=Required.Where(x=>!map.ContainsKey(NormalizeHeader(x))).ToList();
  if(missing.Count>0)throw new InvalidDataException("Missing required Follow Up columns: "+string.Join(", ",missing));
  var first=header.RowNumber();var last=sheet.LastRowUsed()?.RowNumber()??first;
  var result=new List<LegacyFollowUpRow>();var source=Path.GetFileName(path);
  for(var n=first+1;n<=last;n++)
  {
   var row=sheet.Row(n);if(row.IsEmpty())continue;
   string Get(string name)=>map.TryGetValue(NormalizeHeader(name),out var col)?row.Cell(col).GetFormattedString().Trim():"";
   string Date(string name)
   {
    if(!map.TryGetValue(NormalizeHeader(name),out var col))return "";
    var cell=row.Cell(col);
    return cell.TryGetValue<DateTime>(out var dt)?dt.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture):cell.GetFormattedString().Trim();
   }
   string Time()
   {
    var cell=row.Cell(map[NormalizeHeader("Trx Time")]);
    if(cell.TryGetValue<TimeSpan>(out var ts))return ts.ToString(@"hh\:mm\:ss",CultureInfo.InvariantCulture);
    if(cell.TryGetValue<DateTime>(out var dt))return dt.ToString("HH:mm:ss",CultureInfo.InvariantCulture);
    var raw=cell.GetFormattedString().Trim();
    return DateTime.TryParse(raw,CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)?parsed.ToString("HH:mm:ss",CultureInfo.InvariantCulture):raw;
   }
   string Timestamp(string name)
   {
    if(!map.TryGetValue(NormalizeHeader(name),out var col))return "";
    var cell=row.Cell(col);
    if(cell.TryGetValue<DateTime>(out var stamp))return stamp.ToString("yyyy-MM-dd'T'HH:mm:ss",CultureInfo.InvariantCulture);
    var raw=cell.GetFormattedString().Trim();
    return DateTime.TryParse(raw,CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out var parsed)
     ?parsed.ToString("yyyy-MM-dd'T'HH:mm:ss",CultureInfo.InvariantCulture):raw;
   }
   var branch=Get("Branch");var trxDate=Date("Trx Date");var trxTime=Time();
   if(string.IsNullOrWhiteSpace(branch)&&string.IsNullOrWhiteSpace(trxDate)&&string.IsNullOrWhiteSpace(trxTime))continue;
   result.Add(new LegacyFollowUpRow(source,n,branch,Get("Loyalty Phone"),Date("Due Date"),trxDate,trxTime,
    Get("Loyalty Name"),Get("Membership ID"),Get("Action"),Get("Notes"),Timestamp("Updated"),Get("Updated By"),
    Get("Status"),Timestamp("Status Updated"),Date("Modified Due Date"),Timestamp("Modified Date"),Get("Item Code")));
  }
  return result;
 }
 private static string NormalizeHeader(string value)=>string.Join(" ",(value??"").Trim().Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
}
