namespace InsuranceRefill.Core;

public sealed class ImportValidator(ReferenceCodeRepository references)
{
    public async Task<ImportValidationResult> ValidateAsync(
        IEnumerable<IncomingSaleRow> sourceRows,
        bool keepMilk,
        string? allowedBranch = null,
        CancellationToken ct = default)
    {
        var master = await references.GetMasterCodesAsync(ct);
        var milk = await references.GetMilkCodesAsync(ct);
        return ImportValidationRules.Validate(sourceRows, master, milk, keepMilk, allowedBranch);
    }
}
