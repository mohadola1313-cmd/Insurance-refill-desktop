using System.Globalization;

namespace InsuranceRefill.Core;

/// <summary>
/// Single source of truth for sales-row eligibility. Both the preview and the
/// transactional importer call this class so they cannot disagree about a row.
/// </summary>
public static class ImportValidationRules
{
    public static ImportValidationResult Validate(
        IEnumerable<IncomingSaleRow> sourceRows,
        IEnumerable<string> masterCodes,
        IEnumerable<string> milkCodes,
        bool keepMilk,
        string? allowedBranch = null)
    {
        var master = NormalizeCodes(masterCodes);
        var milk = NormalizeCodes(milkCodes);
        if (master.Count == 0)
            throw new InvalidOperationException("Master File is empty. Load Master before importing sales.");
        if (milk.Count == 0)
            throw new InvalidOperationException("Milk reference is not loaded. Load it before importing so milk products can be classified correctly.");

        var accepted = new List<IncomingSaleRow>();
        var rejected = new Dictionary<string, (string Description, int Count)>(StringComparer.OrdinalIgnoreCase);
        var acceptedMilk = 0;

        foreach (var row in sourceRows)
        {
            var code = CodeNormalizer.Normalize(row.ItemCode);

            if (!string.IsNullOrWhiteSpace(allowedBranch) &&
                !string.Equals(row.Branch.Trim(), allowedBranch, StringComparison.OrdinalIgnoreCase))
            {
                AddRejected(rejected, "[BRANCH MISMATCH]", $"Rows outside assigned branch {allowedBranch}");
                continue;
            }

            if (code.Length == 0)
            {
                AddRejected(rejected, "[EMPTY CODE]", "Missing item code");
                continue;
            }

            var isMilk = milk.Contains(code);
            if (!master.Contains(code) && !isMilk)
            {
                AddRejected(rejected, code, row.Description);
                continue;
            }

            if (isMilk && !keepMilk)
                continue;

            if (string.IsNullOrWhiteSpace(row.MembershipId) ||
                string.IsNullOrWhiteSpace(row.Branch) ||
                string.IsNullOrWhiteSpace(row.TrxDate) ||
                string.IsNullOrWhiteSpace(row.TrxTime) ||
                !DateOnly.TryParse(row.TrxDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                !DateTime.TryParse($"{row.TrxDate} {row.TrxTime}", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                AddRejected(rejected, "[INVALID IDENTITY]", "Missing or invalid membership/branch/date/time");
                continue;
            }

            if (isMilk)
                acceptedMilk++;

            accepted.Add(row with { ItemCode = code });
        }

        var rejectedCodes = rejected.Select(x => new RejectedCode(
            x.Key,
            x.Value.Description,
            x.Value.Count,
            x.Key switch
            {
                "[BRANCH MISMATCH]" => "The transaction belongs to a different branch",
                "[EMPTY CODE]" => "Missing item code",
                "[INVALID IDENTITY]" => "Required transaction identity fields are missing or invalid",
                _ => "Code not found in Master or Milk reference"
            })).ToList();

        return new ImportValidationResult(accepted, rejectedCodes, accepted.Count - acceptedMilk, acceptedMilk);
    }

    private static HashSet<string> NormalizeCodes(IEnumerable<string> codes) =>
        codes.Select(CodeNormalizer.Normalize)
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void AddRejected(
        IDictionary<string, (string Description, int Count)> rejected,
        string code,
        string description)
    {
        if (rejected.TryGetValue(code, out var previous))
            rejected[code] = (previous.Description, previous.Count + 1);
        else
            rejected[code] = (description, 1);
    }
}
