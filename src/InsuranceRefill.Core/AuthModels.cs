namespace InsuranceRefill.Core;
public sealed record UserSession(string UserId,string Role,string Branch,string Contact);
public sealed record UserSummary(string UserId,string Role,string Approval,string Branch,string Contact,string CreatedAt);

public sealed record CloudCredentialRecord(string UserId,string PasswordHash,string PasswordSalt,string Role,string Approval,string Branch);
