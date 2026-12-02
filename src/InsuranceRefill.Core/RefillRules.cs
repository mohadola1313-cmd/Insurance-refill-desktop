namespace InsuranceRefill.Core;

public sealed record RefillDueResult(DateOnly DueDate, string Basis, decimal QuantityBasis);

public static class RefillRules
{
    public static RefillDueResult CalculateDueDate(
        DateOnly transactionDate, bool isMilk, decimal milkInvoiceTotalQuantity, decimal nonMilkAverageQuantity,
        )
    {
        if (isMilk)
        {
            var days = milkInvoiceTotalQuantity >= 10m
                ? 28
                : (int)Math.Round(milkInvoiceTotalQuantity * 2.8m, MidpointRounding.AwayFromZero);
            return new RefillDueResult(transactionDate.AddDays(Math.Max(0, days)), "Milk", milkInvoiceTotalQuantity);
        }

        var interval = nonMilkAverageQuantity <= 1.5m ? 28 :
            nonMilkAverageQuantity <= 2.5m ? 56 : 84;
        return new RefillDueResult(transactionDate.AddDays(interval), "Non-milk", nonMilkAverageQuantity);
    }

    public static string BuildPurchaseLineKey(string membershipId, string fullTrxTime, string branch, string itemCode) =>
        string.Join("|", NormalizePart(membershipId), NormalizePart(fullTrxTime),
            NormalizePart(branch).ToUpperInvariant(), NormalizePart(itemCode).ToUpperInvariant());

    public static string BuildInvoiceKey(string membershipId, string trxTime, string branch) =>
        string.Join("|", NormalizePart(membershipId), NormalizePart(trxTime), NormalizePart(branch).ToUpperInvariant());

    private static string NormalizePart(string value) => (value ?? string.Empty).Trim();
}
