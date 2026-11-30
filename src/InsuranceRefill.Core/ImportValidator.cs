namespace InsuranceRefill.Core;

public sealed class ImportValidator(ReferenceCodeRepository references)
{
    public async Task<ImportValidationResult> ValidateAsync(
        IEnumerable<IncomingSaleRow> sourceRows, bool keepMilk, CancellationToken ct = default)
    {
        var master = await references.GetMasterCodesAsync(ct);
        var milk = await references.GetMilkCodesAsync(ct);
        var accepted = new List<IncomingSaleRow>();
        var rejected = new Dictionary<string, (string Description, int Count)>(StringComparer.OrdinalIgnoreCase);
        var acceptedMilk = 0;

        foreach (var row in sourceRows)
        {
            var code = CodeNormalizer.Normalize(row.ItemCode);

            // Critical rule: Milk membership NEVER grants import permission.
            if (code.Length == 0 || !master.Contains(code))
            {
                var key = code.Length == 0 ? "[EMPTY CODE]" : code;
                var old = rejected.GetValueOrDefault(key, (row.Description, 0));
                rejected[key] = (old.Item1, old.Item2 + 1);
                continue;
            }

            var isMilk = milk.Contains(code);
            if (isMilk && !keepMilk) continue; // accepted by Master, omitted only because user opted out of milk rows

            if (isMilk) acceptedMilk++;
            accepted.Add(row with { ItemCode = code });
        }

        var rejectedRows = rejected.Select(x => new RejectedCode(
            x.Key, x.Value.Description, x.Value.Count,
            x.Key == "[EMPTY CODE]" ? "Missing item code" : "Code not found in Master File")).ToList();

        return new ImportValidationResult(accepted, rejectedRows, accepted.Count - acceptedMilk, acceptedMilk);
    }
}
