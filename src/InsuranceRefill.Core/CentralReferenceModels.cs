namespace InsuranceRefill.Core;

public sealed record CentralReferenceSnapshot(string Version, string PublishedAt,
    IReadOnlyList<MasterCode> Master, IReadOnlyList<MasterCode> Milk);
