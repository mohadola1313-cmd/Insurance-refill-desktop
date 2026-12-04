namespace InsuranceRefill.Core;

public sealed record MasterCode(string Code, string? Description = null);
public sealed record MasterDiff(
    IReadOnlyList<MasterCode> Added,
    IReadOnlyList<MasterCode> Removed,
    IReadOnlyList<MasterCode> Unchanged)
{
    public int AddedCount => Added.Count;
    public int RemovedCount => Removed.Count;
    public int UnchangedCount => Unchanged.Count;
}
public sealed record MasterRefreshResult(int Added, int Removed, int TotalCodes, DateTimeOffset RefreshedAt);
