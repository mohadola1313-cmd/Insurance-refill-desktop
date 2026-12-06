using ClosedXML.Excel;

namespace InsuranceRefill.Core;

public sealed class MasterWorkbookReader
{
    // Header values are compared after CodeNormalizer removes whitespace.
    // Keep these tokens normalized the same way, including Milk-specific labels.
    private static readonly HashSet<string> HeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CODE", "ITEMCODE", "PRODUCTCODE", "MATERIALCODE", "SKU",
        "MILKCODE", "MILKCODES", "MILKITEMCODE", "MILKPRODUCTCODE"
    };

    public IReadOnlyList<MasterCode> Read(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Master workbook was not found.", filePath);

        using var workbook = new XLWorkbook(filePath);
        var sheet = workbook.Worksheets.FirstOrDefault()
            ?? throw new InvalidDataException("The Master workbook has no worksheet.");

        var first = sheet.FirstRowUsed()?.RowNumber() ?? 1;
        var last = sheet.LastRowUsed()?.RowNumber() ?? first;
        var codes = new Dictionary<string, MasterCode>(StringComparer.OrdinalIgnoreCase);

        for (var row = first; row <= last; row++)
        {
            var cell = sheet.Cell(row, 1);
            var raw = cell.GetFormattedString().Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var normalized = CodeNormalizer.Normalize(raw);
            // Ignore a recognized header even when the workbook has title/blank rows above it.
            if (HeaderNames.Contains(normalized)) continue;

            if (!codes.ContainsKey(normalized))
                codes[normalized] = new MasterCode(normalized);
        }

        if (codes.Count == 0)
            throw new InvalidDataException("No product codes were found in column A.");

        return codes.Values.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
