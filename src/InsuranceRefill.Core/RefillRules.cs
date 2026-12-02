namespace InsuranceRefill.Core;

public sealed record RefillDueResult(DateOnly DueDate, string Basis, decimal QuantityBasis);

public sealed record RefillRuleSettings(
    decimal MilkQuantityThreshold=10m,int MilkThresholdDays=28,decimal MilkMultiplier=2.8m,
    decimal NonMilkLowMaximum=1.5m,decimal NonMilkMidMaximum=2.5m,
    int NonMilkLowDays=28,int NonMilkMidDays=56,int NonMilkHighDays=84)
{
    public static RefillRuleSettings Default { get; }=new();
}

public static class RefillRules
{
    public static RefillDueResult CalculateDueDate(
        DateOnly transactionDate, bool isMilk, decimal milkInvoiceTotalQuantity, decimal nonMilkAverageQuantity,
        RefillRuleSettings? settings=null)
    {
        settings ??= RefillRuleSettings.Default;
        if (isMilk)
        {
            var days = milkInvoiceTotalQuantity >= settings.MilkQuantityThreshold
                ? settings.MilkThresholdDays
                : (int)Math.Round(milkInvoiceTotalQuantity * settings.MilkMultiplier, MidpointRounding.AwayFromZero);
            return new RefillDueResult(transactionDate.AddDays(Math.Max(0, days)), "Milk", milkInvoiceTotalQuantity);
        }

        var interval = nonMilkAverageQuantity <= settings.NonMilkLowMaximum ? settings.NonMilkLowDays :
            nonMilkAverageQuantity <= settings.NonMilkMidMaximum ? settings.NonMilkMidDays : settings.NonMilkHighDays;
        return new RefillDueResult(transactionDate.AddDays(interval), "Non-milk", nonMilkAverageQuantity);
    }

    public static string BuildPurchaseLineKey(string membershipId, string fullTrxTime, string branch, string itemCode) =>
        string.Join("|", NormalizePart(membershipId), NormalizePart(fullTrxTime),
            NormalizePart(branch).ToUpperInvariant(), NormalizePart(itemCode).ToUpperInvariant());

    public static string BuildInvoiceKey(string membershipId, string trxTime, string branch) =>
        string.Join("|", NormalizePart(membershipId), NormalizePart(trxTime), NormalizePart(branch).ToUpperInvariant());

    private static string NormalizePart(string value) => (value ?? string.Empty).Trim();
}
