using System.Text;

namespace InsuranceRefill.Core;

public static class CodeNormalizer
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        // Keep leading zeroes; normalize whitespace and casing only.
        return string.Concat(value.Trim().Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
    }
}