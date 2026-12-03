using ClosedXML.Excel;
using System.Globalization;

namespace InsuranceRefill.Core;

public sealed record ExcelImportResult(
    IReadOnlyList<IncomingSaleRow> Rows,
    string WorksheetName,
    int DataRowCount,
    IReadOnlyList<string> Warnings);

public sealed class ExcelImportService
{
    private static readonly string[] RequiredHeaders =
    [
        "Location", "Receipt Number", "Trx Month", "Trx Date", "Trx Time",
        "Membership ID", "Loyalty Name", "Loyalty Phone", "Code",
        "Description", "Quantity", "Pre-Net Value"
    ];

    public ExcelImportResult ReadWorkbook(string filePath)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("Excel file was not found.", filePath);
        using var workbook = new XLWorkbook(filePath);
        var worksheet = workbook.Worksheets.FirstOrDefault()
            ?? throw new InvalidDataException("The workbook contains no worksheet.");
        var headerMap = BuildHeaderMap(worksheet);
        var missing = RequiredHeaders.Where(h => !headerMap.ContainsKey(h)).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException($"The workbook is missing required columns: {string.Join(", ", missing)}");

        var rows = new List<IncomingSaleRow>();
        var warnings = new List<string>();
        var firstRow = worksheet.FirstRowUsed()?.RowNumber() ?? 1;
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? firstRow;
        var sourceFile = Path.GetFileName(filePath);
        var payerCodeColumn = headerMap.TryGetValue("Nphies Payer Code", out var payerColumn) ? payerColumn : 0;

        for (var rowNumber = firstRow + 1; rowNumber <= lastRow; rowNumber++)
        {
            var row = worksheet.Row(rowNumber);
            if (row.IsEmpty()) continue;
            var code = Text(row, headerMap["Code"]);
            if (string.IsNullOrWhiteSpace(code)) { warnings.Add($"Row {rowNumber}: empty Code; row skipped."); continue; }
            var quantityText = Text(row, headerMap["Quantity"]);
            if (!TryDecimal(row.Cell(headerMap["Quantity"]), quantityText, out var quantity))
            { warnings.Add($"Row {rowNumber}: invalid Quantity '{quantityText}'; row skipped."); continue; }
            var preNetText = Text(row, headerMap["Pre-Net Value"]);
            if (!TryDecimal(row.Cell(headerMap["Pre-Net Value"]), preNetText, out var preNet))
            { warnings.Add($"Row {rowNumber}: invalid Pre-Net Value '{preNetText}'; using 0."); preNet = 0m; }

            rows.Add(new IncomingSaleRow(
                ReceiptNumber: Text(row, headerMap["Receipt Number"]),
                Branch: Text(row, headerMap["Location"]),
                TrxMonth: Text(row, headerMap["Trx Month"]),
                TrxDate: DateOrText(row.Cell(headerMap["Trx Date"])),
                TrxTime: TimeOnlyText(row.Cell(headerMap["Trx Time"])),
                LoyaltyName: Text(row, headerMap["Loyalty Name"]),
                LoyaltyPhone: Text(row, headerMap["Loyalty Phone"]),
                ItemCode: CodeNormalizer.Normalize(code),
                Description: Text(row, headerMap["Description"]),
                Quantity: quantity, PreNetValue: preNet,
                MembershipId: Text(row, headerMap["Membership ID"]),
                SourceFile: sourceFile,
                NphiesPayerCode: payerCodeColumn > 0 ? Text(row, payerCodeColumn) : ""));
        }
        return new ExcelImportResult(rows, worksheet.Name, lastRow - firstRow, warnings);
    }

    private static Dictionary<string, int> BuildHeaderMap(IXLWorksheet worksheet)
    {
        var headerRow = worksheet.FirstRowUsed() ?? throw new InvalidDataException("The worksheet is empty.");
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in headerRow.CellsUsed())
        {
            var header = string.Join(" ", cell.GetString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (!string.IsNullOrWhiteSpace(header) && !map.ContainsKey(header)) map[header] = cell.Address.ColumnNumber;
        }
        return map;
    }

    private static string Text(IXLRow row, int column) => row.Cell(column).GetFormattedString().Trim();
    private static string DateOrText(IXLCell cell)
    {
        if (cell.TryGetValue<DateTime>(out var dt)) return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return cell.GetFormattedString().Trim();
    }
    private static string TimeOnlyText(IXLCell cell)
    {
        if (cell.TryGetValue<TimeSpan>(out var ts)) return ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        if (cell.TryGetValue<DateTime>(out var dt)) return dt.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var raw = cell.GetFormattedString().Trim();
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : raw;
    }
    private static bool TryDecimal(IXLCell cell, string text, out decimal value)
    {
        if (cell.TryGetValue<decimal>(out value)) return true;
        if (decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value)) return true;
        if (decimal.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out value)) return true;
        value = 0m; return false;
    }
}
