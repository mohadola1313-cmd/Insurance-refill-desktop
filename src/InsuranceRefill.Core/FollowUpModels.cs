namespace InsuranceRefill.Core;

public sealed record FollowUpRecord(
    string FollowUpKey, string Branch, string LoyaltyPhone, string MembershipId,
    string TrxDate, string TrxTime, string LoyaltyName, string? Action,
    string? Notes, string? ModifiedStatus, string? ModifiedDueDate,
    string? Updated, string? UpdatedBy);

public sealed record EffectiveStatus(string AutoStatus, string? ModifiedStatus)
{
    public string Value => string.IsNullOrWhiteSpace(ModifiedStatus) ? AutoStatus : ModifiedStatus!;
    public bool IsModified => !string.IsNullOrWhiteSpace(ModifiedStatus);
}
