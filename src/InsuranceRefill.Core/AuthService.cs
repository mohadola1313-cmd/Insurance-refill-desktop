using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed class AuthService(Database database)
{
 private const int Iterations=210_000,HashBytes=32;
 private static readonly ConcurrentDictionary<string,(int Count,DateTimeOffset LockedUntil)> Attempts=new(StringComparer.OrdinalIgnoreCase);

 public async Task<bool> HasAdminAsync(CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();q.CommandText="SELECT COUNT(*) FROM Users WHERE Role='admin';";
  return Convert.ToInt32(await q.ExecuteScalarAsync(ct))>0;
 }
 public async Task CreateInitialAdminAsync(string userId,string password,string confirmPassword,string contact,CancellationToken ct=default)
 {
  userId=NormalizeUserId(userId);ValidatePassword(password);if(password!=confirmPassword)throw new InvalidOperationException("Passwords do not match.");
  await using var c=await database.OpenAsync(ct);var count=c.CreateCommand();count.CommandText="SELECT COUNT(*) FROM Users WHERE Role='admin';";
  if(Convert.ToInt32(await count.ExecuteScalarAsync(ct))>0)throw new InvalidOperationException("An Admin account already exists.");
  await InsertUserAsync(c,userId,password,"admin","approved","",contact,ct);
 }
 public async Task RegisterBranchAsync(string branch,string password,string confirmPassword,string contact,CancellationToken ct=default)
 {
  branch=NormalizeBranch(branch);ValidatePassword(password);if(password!=confirmPassword)throw new InvalidOperationException("Passwords do not match.");
  await using var c=await database.OpenAsync(ct);
  var exists=c.CreateCommand();exists.CommandText="SELECT 1 FROM Users WHERE UserId=$id COLLATE NOCASE;";
  exists.Parameters.AddWithValue("$id",branch);if(await exists.ExecuteScalarAsync(ct)is not null)throw new InvalidOperationException("This branch account already exists.");
  await InsertUserAsync(c,branch,password,"user","pending",branch,contact,ct);
 }
 public async Task CreateBranchUserAsync(string branch,string password,string contact,CancellationToken ct=default)
 {
  branch=NormalizeBranch(branch);ValidatePassword(password);await using var c=await database.OpenAsync(ct);
  var exists=c.CreateCommand();exists.CommandText="SELECT 1 FROM Users WHERE UserId=$id COLLATE NOCASE;";exists.Parameters.AddWithValue("$id",branch);
  if(await exists.ExecuteScalarAsync(ct)is not null)throw new InvalidOperationException("This branch account already exists.");
  await InsertUserAsync(c,branch,password,"user","approved",branch,contact,ct);
 }
 public async Task<UserSession> LoginAsync(string userId,string password,CancellationToken ct=default)
 {
  userId=NormalizeUserId(userId);var now=DateTimeOffset.UtcNow;
  if(Attempts.TryGetValue(userId,out var attempt)&&attempt.LockedUntil>now)
   throw new InvalidOperationException($"Too many failed attempts. Try again after {attempt.LockedUntil.LocalDateTime:t}.");
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();
  q.CommandText="SELECT PasswordHash,PasswordSalt,Role,Approval,Branch,Contact FROM Users WHERE UserId=$id COLLATE NOCASE;";
  q.Parameters.AddWithValue("$id",userId);
  await using var rd=await q.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct)||!Verify(password,rd.IsDBNull(0)?"":rd.GetString(0),rd.IsDBNull(1)?"":rd.GetString(1)))
  {
   var count=Attempts.TryGetValue(userId,out var old)?old.Count+1:1;
   Attempts[userId]=(count,count>=5?now.AddMinutes(15):DateTimeOffset.MinValue);
   throw new InvalidOperationException("Incorrect User ID or password.");
  }
  var role=rd.GetString(2);var approval=rd.GetString(3);var branch=rd.GetString(4);var contact=rd.GetString(5);
  Attempts.TryRemove(userId,out _);
  if(!string.Equals(approval,"approved",StringComparison.OrdinalIgnoreCase))
   throw new InvalidOperationException(approval.Equals("pending",StringComparison.OrdinalIgnoreCase)
    ?"Your branch registration is waiting for Admin approval.":"This account is not approved.");
  return new UserSession(userId,role,branch,contact);
 }
 public async Task<UserSession> LoginForCentralValidationAsync(string userId,string password,CancellationToken ct=default)
 {
  userId=NormalizeUserId(userId);var now=DateTimeOffset.UtcNow;
  if(Attempts.TryGetValue(userId,out var attempt)&&attempt.LockedUntil>now)
   throw new InvalidOperationException($"Too many failed attempts. Try again after {attempt.LockedUntil.LocalDateTime:t}.");
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();
  q.CommandText="SELECT PasswordHash,PasswordSalt,Role,Approval,Branch,Contact FROM Users WHERE UserId=$id COLLATE NOCASE;";
  q.Parameters.AddWithValue("$id",userId);
  await using var rd=await q.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct)||!Verify(password,rd.IsDBNull(0)?"":rd.GetString(0),rd.IsDBNull(1)?"":rd.GetString(1)))
  {
   var count=Attempts.TryGetValue(userId,out var old)?old.Count+1:1;
   Attempts[userId]=(count,count>=5?now.AddMinutes(15):DateTimeOffset.MinValue);
   throw new InvalidOperationException("Incorrect User ID or password.");
  }
  var role=rd.GetString(2);var approval=rd.GetString(3);var branch=rd.GetString(4);var contact=rd.GetString(5);
  Attempts.TryRemove(userId,out _);
  if(string.Equals(role,"admin",StringComparison.OrdinalIgnoreCase)&&
     !string.Equals(approval,"approved",StringComparison.OrdinalIgnoreCase))
   throw new InvalidOperationException("The local Admin account is not approved.");
  if(!string.Equals(role,"admin",StringComparison.OrdinalIgnoreCase)&&
     !string.Equals(role,"user",StringComparison.OrdinalIgnoreCase)&&
     !string.Equals(role,"branch",StringComparison.OrdinalIgnoreCase))
   throw new InvalidOperationException("This account has an unsupported role.");
  return new UserSession(userId,role,branch,contact);
 }

 public async Task<UserSession> UpdateLocalCredentialFromCloudAsync(string userId,string password,string cloudRole,string cloudBranch,CancellationToken ct=default)
 {
  userId=NormalizeUserId(userId);ValidatePassword(password);
  Attempts.TryRemove(userId,out _);
  var role=(cloudRole??"").Trim().ToLowerInvariant();
  if(role!="admin"&&role!="branch")throw new InvalidOperationException("The central account has an unsupported role.");
  if(role=="branch")cloudBranch=NormalizeBranch(cloudBranch);else cloudBranch="";
  var (hash,salt)=Hash(password);var now=DateTimeOffset.UtcNow.ToString("O");
  await using var c=await database.OpenAsync(ct);
  var find=c.CreateCommand();find.CommandText="SELECT UserId,Role,Contact FROM Users WHERE UserId=$id COLLATE NOCASE LIMIT 1;";
  find.Parameters.AddWithValue("$id",userId);
  string? actualId=null;string existingRole="";string contact="";
  await using(var rd=await find.ExecuteReaderAsync(ct))
   if(await rd.ReadAsync(ct)){actualId=rd.GetString(0);existingRole=rd.GetString(1);contact=rd.GetString(2);}
  if(role=="admin")
  {
   if(actualId is null||!string.Equals(existingRole,"admin",StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("A central Admin identity cannot create or elevate a local Admin account.");
   var update=c.CreateCommand();
   update.CommandText="UPDATE Users SET PasswordHash=$hash,PasswordSalt=$salt,Approval='approved',UpdatedAt=$at WHERE UserId=$id;";
   update.Parameters.AddWithValue("$hash",hash);update.Parameters.AddWithValue("$salt",salt);update.Parameters.AddWithValue("$at",now);update.Parameters.AddWithValue("$id",actualId);
   await update.ExecuteNonQueryAsync(ct);
   return new UserSession(actualId,"admin","",contact);
  }
  if(string.Equals(existingRole,"admin",StringComparison.OrdinalIgnoreCase))
   throw new InvalidOperationException("A branch cloud account cannot replace the local Admin account.");
  if(actualId is null)
  {
   await InsertUserAsync(c,userId,password,"user","approved",cloudBranch,"",ct);
   actualId=userId;
  }
  else
  {
   var update=c.CreateCommand();
   update.CommandText="UPDATE Users SET PasswordHash=$hash,PasswordSalt=$salt,Role='user',Approval='approved',Branch=$branch,UpdatedAt=$at WHERE UserId=$id;";
   update.Parameters.AddWithValue("$hash",hash);update.Parameters.AddWithValue("$salt",salt);update.Parameters.AddWithValue("$branch",cloudBranch);
   update.Parameters.AddWithValue("$at",now);update.Parameters.AddWithValue("$id",actualId);
   await update.ExecuteNonQueryAsync(ct);
  }
  return new UserSession(actualId,"user",cloudBranch,contact);
 }

 public async Task<IReadOnlyList<CloudCredentialRecord>> GetCloudCredentialsAsync(CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();
  q.CommandText="SELECT UserId,PasswordHash,PasswordSalt,Role,Approval,Branch FROM Users ORDER BY Role,Branch,UserId;";
  var result=new List<CloudCredentialRecord>();await using var rd=await q.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))
   result.Add(new CloudCredentialRecord(rd.GetString(0),rd.GetString(1),rd.GetString(2),rd.GetString(3),rd.GetString(4),rd.GetString(5)));
  return result;
 }
 public async Task<IReadOnlyList<UserSummary>> GetUsersAsync(CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();
  q.CommandText="SELECT UserId,Role,Approval,Branch,Contact,CreatedAt FROM Users ORDER BY Role,Branch,UserId;";
  var result=new List<UserSummary>();await using var rd=await q.ExecuteReaderAsync(ct);
  while(await rd.ReadAsync(ct))result.Add(new UserSummary(rd.GetString(0),rd.GetString(1),rd.GetString(2),rd.GetString(3),rd.GetString(4),rd.GetString(5)));
  return result;
 }
 public async Task SetApprovalAsync(string userId,bool approved,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var q=c.CreateCommand();
  q.CommandText="UPDATE Users SET Approval=$approval,UpdatedAt=$at WHERE UserId=$id AND Role='user';";
  q.Parameters.AddWithValue("$approval",approved?"approved":"rejected");q.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));q.Parameters.AddWithValue("$id",userId);
  if(await q.ExecuteNonQueryAsync(ct)==0)throw new InvalidOperationException("Branch user was not found.");
 }
 public async Task ResetPasswordAsync(string userId,string newPassword,CancellationToken ct=default)
 {
  ValidatePassword(newPassword);await using var c=await database.OpenAsync(ct);
  var (hash,salt)=Hash(newPassword);var q=c.CreateCommand();
  q.CommandText="UPDATE Users SET PasswordHash=$hash,PasswordSalt=$salt,UpdatedAt=$at WHERE UserId=$id COLLATE NOCASE;";
  q.Parameters.AddWithValue("$hash",hash);q.Parameters.AddWithValue("$salt",salt);q.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));q.Parameters.AddWithValue("$id",userId);
  if(await q.ExecuteNonQueryAsync(ct)==0)throw new InvalidOperationException("User was not found.");
 }
 private static async Task InsertUserAsync(SqliteConnection c,string id,string password,string role,string approval,string branch,string contact,CancellationToken ct)
 {
  var (hash,salt)=Hash(password);var now=DateTimeOffset.UtcNow.ToString("O");var q=c.CreateCommand();
  q.CommandText="INSERT INTO Users(UserId,PasswordHash,PasswordSalt,Role,Approval,Branch,Contact,CreatedAt,UpdatedAt) VALUES($id,$hash,$salt,$role,$approval,$branch,$contact,$created,$updated);";
  q.Parameters.AddWithValue("$id",id);q.Parameters.AddWithValue("$hash",hash);q.Parameters.AddWithValue("$salt",salt);
  q.Parameters.AddWithValue("$role",role);q.Parameters.AddWithValue("$approval",approval);q.Parameters.AddWithValue("$branch",branch);
  q.Parameters.AddWithValue("$contact",contact??"");q.Parameters.AddWithValue("$created",now);q.Parameters.AddWithValue("$updated",now);
  await q.ExecuteNonQueryAsync(ct);
 }
 private static (string Hash,string Salt) Hash(string password)
 {
  var salt=RandomNumberGenerator.GetBytes(16);
  var hash=Rfc2898DeriveBytes.Pbkdf2(password,salt,Iterations,HashAlgorithmName.SHA256,HashBytes);
  return(Convert.ToBase64String(hash),Convert.ToBase64String(salt));
 }
 private static bool Verify(string password,string storedHash,string storedSalt)
 {
  try{var salt=Convert.FromBase64String(storedSalt);var expected=Convert.FromBase64String(storedHash);
   var actual=Rfc2898DeriveBytes.Pbkdf2(password,salt,Iterations,HashAlgorithmName.SHA256,HashBytes);
   return CryptographicOperations.FixedTimeEquals(actual,expected);}catch{return false;}
 }
 private static string NormalizeUserId(string value)
 {
  var id=(value??"").Trim();if(id.Length<2||id.Length>50)throw new InvalidOperationException("User ID must contain 2 to 50 characters.");
  return id;
 }
 private static string NormalizeBranch(string value)
 {
  var branch=Regex.Replace((value??"").Trim(),@"\s+"," ");
  if(!Regex.IsMatch(branch,@"^[A-Za-z0-9\u0600-\u06FF][A-Za-z0-9\u0600-\u06FF _.-]{1,49}$"))
   throw new InvalidOperationException("Use 2 to 50 letters, numbers, spaces, dots, underscores or hyphens for the branch.");
  return branch;
 }
 private static void ValidatePassword(string password)
 {if(string.IsNullOrEmpty(password)||password.Length<6||password.Length>128)throw new InvalidOperationException("Password must contain 6 to 128 characters.");}
}
