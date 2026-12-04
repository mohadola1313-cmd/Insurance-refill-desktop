namespace InsuranceRefill.Core;
public sealed record LegacyFollowUpRow(
 string SourceFile,int SourceRowNumber,string Branch,string LoyaltyPhone,string DueDate,string TrxDate,string TrxTime,
 string LoyaltyName,string MembershipId,string Action,string Notes,string Updated,string UpdatedBy,string Status,
 string StatusUpdated,string ModifiedDueDate,string ModifiedDate,string ItemCode);
public sealed record LegacyMigrationResult(int TotalRows,int MatchedRows,int UnmatchedRows,int AppliedStatusOverrides,
 int AppliedDueDateOverrides,IReadOnlyList<string> UnmatchedReasons);
