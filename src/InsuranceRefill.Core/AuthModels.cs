namespace InsuranceRefill.Core;
public sealed record UserSession(string UserId,string Role,string Branch,string Contact,string AccessToken = "",string RefreshToken = "",string BranchSessionId = "");
public sealed record UserSummary(string UserId,string Role,string Approval,string Branch,string Contact,string CreatedAt);
