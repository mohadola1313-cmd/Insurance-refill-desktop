using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace InsuranceRefill.Core;

public sealed record MedicalDocument(
 string DocumentId,string Branch,string MembershipId,string DocumentType,string OriginalFileName,
 string LocalFilePath,string? DriveFileId,string MimeType,long FileSize,string Sha256,
 string UploadedAt,string UploadedBy,string? Notes,string SyncStatus);

public sealed class MedicalDocumentsService(Database database)
{
 private const long MaxFileBytes=25L*1024*1024;
 private static readonly HashSet<string> AllowedExtensions=new(StringComparer.OrdinalIgnoreCase){".jpg",".jpeg",".png",".pdf"};
 public string StorageRoot=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive","MedicalDocuments");

 public async Task InitializeAsync(CancellationToken ct=default)
 {
  Directory.CreateDirectory(StorageRoot);
  await using var c=await database.OpenAsync(ct);
  var cmd=c.CreateCommand();
  cmd.CommandText="""
   CREATE TABLE IF NOT EXISTS MedicalDocuments(
    DocumentID TEXT PRIMARY KEY,Branch TEXT NOT NULL DEFAULT '',MembershipID TEXT NOT NULL,
    DocumentType TEXT NOT NULL,OriginalFileName TEXT NOT NULL,LocalFilePath TEXT NOT NULL,
    DriveFileID TEXT NULL,MimeType TEXT NOT NULL,FileSize INTEGER NOT NULL,SHA256 TEXT NOT NULL,
    UploadedAt TEXT NOT NULL,UploadedBy TEXT NOT NULL,Notes TEXT NULL,SyncStatus TEXT NOT NULL DEFAULT 'Pending',
    IsDeleted INTEGER NOT NULL DEFAULT 0);
   CREATE UNIQUE INDEX IF NOT EXISTS UX_MedicalDocuments_Dedupe ON MedicalDocuments(MembershipID,Branch,SHA256) WHERE IsDeleted=0;
   CREATE INDEX IF NOT EXISTS IX_MedicalDocuments_Search ON MedicalDocuments(MembershipID,Branch,UploadedAt);
   CREATE TABLE IF NOT EXISTS MedicalDocumentSyncQueue(
    QueueID TEXT PRIMARY KEY,DocumentID TEXT NOT NULL,Operation TEXT NOT NULL,AttemptCount INTEGER NOT NULL DEFAULT 0,
    NextRetryAt TEXT NULL,LastError TEXT NULL,Status TEXT NOT NULL DEFAULT 'Pending',CreatedAt TEXT NOT NULL,
    FOREIGN KEY(DocumentID) REFERENCES MedicalDocuments(DocumentID));
   CREATE INDEX IF NOT EXISTS IX_MedicalDocumentSyncQueue_Status ON MedicalDocumentSyncQueue(Status,NextRetryAt);
  """;
  await cmd.ExecuteNonQueryAsync(ct);
 }

 public async Task<MedicalDocument> UploadLocalAsync(string sourcePath,string membershipId,string branch,string documentType,string uploadedBy,string? notes,CancellationToken ct=default)
 {
  if(string.IsNullOrWhiteSpace(membershipId))throw new ArgumentException("Membership ID is required.");
  var extension=Path.GetExtension(sourcePath);
  if(!AllowedExtensions.Contains(extension))throw new InvalidOperationException("Only JPG, JPEG, PNG and PDF files are supported.");
  var info=new FileInfo(sourcePath);
  if(!info.Exists)throw new FileNotFoundException("Selected medical document was not found.",sourcePath);
  if(info.Length==0||info.Length>MaxFileBytes)throw new InvalidOperationException("File must be between 1 byte and 25 MB.");
  await using var hashStream=new FileStream(sourcePath,FileMode.Open,FileAccess.Read,FileShare.Read);
  var hash=Convert.ToHexString(await SHA256.HashDataAsync(hashStream,ct));
  await InitializeAsync(ct);
  await using var c=await database.OpenAsync(ct);
  var duplicate=c.CreateCommand();
  duplicate.CommandText="SELECT DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,DriveFileID,MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus FROM MedicalDocuments WHERE MembershipID=$member AND Branch=$branch AND SHA256=$hash AND IsDeleted=0 LIMIT 1;";
  duplicate.Parameters.AddWithValue("$member",membershipId.Trim());duplicate.Parameters.AddWithValue("$branch",branch??"");duplicate.Parameters.AddWithValue("$hash",hash);
  await using(var rd=await duplicate.ExecuteReaderAsync(ct))
   if(await rd.ReadAsync(ct))return ReadDocument(rd);
  var id=Guid.NewGuid().ToString("N");
  var safeBranch=SafeSegment(string.IsNullOrWhiteSpace(branch)?"Unassigned":branch);
  var safeMember=SafeSegment(membershipId);
  var folder=Path.Combine(StorageRoot,safeBranch,safeMember);Directory.CreateDirectory(folder);
  var destination=Path.Combine(folder,id+extension.ToLowerInvariant());
  await using(var input=new FileStream(sourcePath,FileMode.Open,FileAccess.Read,FileShare.Read))
  await using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None))
   await input.CopyToAsync(output,ct);
  var now=DateTimeOffset.UtcNow.ToString("O");
  var cmd=c.CreateCommand();
  cmd.CommandText="INSERT INTO MedicalDocuments(DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus) VALUES($id,$branch,$member,$type,$name,$path,$mime,$size,$hash,$at,$by,$notes,'Pending');";
  cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$branch",branch??"");cmd.Parameters.AddWithValue("$member",membershipId.Trim());
  cmd.Parameters.AddWithValue("$type",documentType);cmd.Parameters.AddWithValue("$name",Path.GetFileName(sourcePath));cmd.Parameters.AddWithValue("$path",destination);
  cmd.Parameters.AddWithValue("$mime",MimeFor(extension));cmd.Parameters.AddWithValue("$size",info.Length);cmd.Parameters.AddWithValue("$hash",hash);
  cmd.Parameters.AddWithValue("$at",now);cmd.Parameters.AddWithValue("$by",uploadedBy);cmd.Parameters.AddWithValue("$notes",notes??"");
  await cmd.ExecuteNonQueryAsync(ct);
  var queue=c.CreateCommand();queue.CommandText="INSERT INTO MedicalDocumentSyncQueue(QueueID,DocumentID,Operation,Status,CreatedAt) VALUES($q,$id,'Upload','Pending',$at);";
  queue.Parameters.AddWithValue("$q",Guid.NewGuid().ToString("N"));queue.Parameters.AddWithValue("$id",id);queue.Parameters.AddWithValue("$at",now);await queue.ExecuteNonQueryAsync(ct);
  return new MedicalDocument(id,branch??"",membershipId.Trim(),documentType,Path.GetFileName(sourcePath),destination,null,MimeFor(extension),info.Length,hash,now,uploadedBy,notes,"Pending");
 }

 public async Task<IReadOnlyList<MedicalDocument>> SearchForMemberAsync(string membershipId,string branch,CancellationToken ct=default)
 {
  membershipId=(membershipId??"").Trim();branch=(branch??"").Trim();
  if(membershipId.Length==0||branch.Length==0)throw new ArgumentException("Membership ID and branch are required for customer document access.");
  await InitializeAsync(ct);await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,DriveFileID,MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus FROM MedicalDocuments WHERE IsDeleted=0 AND MembershipID=$member COLLATE NOCASE AND Branch=$branch COLLATE NOCASE ORDER BY UploadedAt DESC LIMIT 200;";
  cmd.Parameters.AddWithValue("$member",membershipId);cmd.Parameters.AddWithValue("$branch",branch);
  var list=new List<MedicalDocument>();await using var rd=await cmd.ExecuteReaderAsync(ct);while(await rd.ReadAsync(ct))list.Add(ReadDocument(rd));return list;
 }

 public async Task<IReadOnlyList<MedicalDocument>> SearchAsync(string query,string? branch=null,CancellationToken ct=default)
 {
  await InitializeAsync(ct);query=(query??"").Trim();
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,DriveFileID,MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus FROM MedicalDocuments WHERE IsDeleted=0 AND ($branch IS NULL OR Branch=$branch COLLATE NOCASE) AND ($query='' OR MembershipID LIKE $q OR OriginalFileName LIKE $q OR DocumentType LIKE $q OR Notes LIKE $q) ORDER BY UploadedAt DESC LIMIT 500;";
  cmd.Parameters.AddWithValue("$branch",branch is null?DBNull.Value:branch);cmd.Parameters.AddWithValue("$query",query);cmd.Parameters.AddWithValue("$q","%"+query+"%");
  var list=new List<MedicalDocument>();await using var rd=await cmd.ExecuteReaderAsync(ct);while(await rd.ReadAsync(ct))list.Add(ReadDocument(rd));return list;
 }

 public async Task<IReadOnlyList<MedicalDocument>> GetPendingUploadsAsync(string branch,CancellationToken ct=default)
 {
  await InitializeAsync(ct);await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT d.DocumentID,d.Branch,d.MembershipID,d.DocumentType,d.OriginalFileName,d.LocalFilePath,d.DriveFileID,d.MimeType,d.FileSize,d.SHA256,d.UploadedAt,d.UploadedBy,d.Notes,d.SyncStatus FROM MedicalDocuments d JOIN MedicalDocumentSyncQueue q ON q.DocumentID=d.DocumentID WHERE q.Operation='Upload' AND q.Status IN ('Pending','Retry') AND (q.NextRetryAt IS NULL OR q.NextRetryAt<=$now) AND d.IsDeleted=0 AND d.Branch=$branch COLLATE NOCASE ORDER BY q.CreatedAt;";
  cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToString("O"));cmd.Parameters.AddWithValue("$branch",branch);var list=new List<MedicalDocument>();await using var rd=await cmd.ExecuteReaderAsync(ct);while(await rd.ReadAsync(ct))list.Add(ReadDocument(rd));return list;
 }

 public async Task MarkUploadedAsync(string documentId,string driveFileId,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
  var d=c.CreateCommand();d.Transaction=(SqliteTransaction)tx;d.CommandText="UPDATE MedicalDocuments SET DriveFileID=$drive,SyncStatus='Synced' WHERE DocumentID=$id;";
  d.Parameters.AddWithValue("$drive",driveFileId);d.Parameters.AddWithValue("$id",documentId);await d.ExecuteNonQueryAsync(ct);
  var q=c.CreateCommand();q.Transaction=(SqliteTransaction)tx;q.CommandText="UPDATE MedicalDocumentSyncQueue SET Status='Completed',LastError=NULL WHERE DocumentID=$id AND Operation='Upload';";q.Parameters.AddWithValue("$id",documentId);await q.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
 }

 public async Task MarkRetryAsync(string documentId,string error,CancellationToken ct=default)
 {
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="UPDATE MedicalDocumentSyncQueue SET AttemptCount=AttemptCount+1,Status='Retry',LastError=$error,NextRetryAt=$next WHERE DocumentID=$id AND Operation='Upload';";
  cmd.Parameters.AddWithValue("$error",error.Length>1000?error[..1000]:error);cmd.Parameters.AddWithValue("$next",DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));cmd.Parameters.AddWithValue("$id",documentId);await cmd.ExecuteNonQueryAsync(ct);
  var d=c.CreateCommand();d.CommandText="UPDATE MedicalDocuments SET SyncStatus='Sync Failed' WHERE DocumentID=$id;";d.Parameters.AddWithValue("$id",documentId);await d.ExecuteNonQueryAsync(ct);
 }

 public async Task<MedicalDocument> GetDocumentForDeletionAsync(string documentId,string branch,string membershipId,string actorUser,CancellationToken ct=default)
 {
  await ValidateDeleteActorAsync(actorUser,branch,ct);
  return await GetDocumentForDeletionCoreAsync(documentId,branch,membershipId,ct);
 }

 public async Task<MedicalDocument> GetDocumentForDeletionAsync(string documentId,string branch,string membershipId,UserSession actor,CancellationToken ct=default)
 {
  ValidateDeleteActor(actor,branch);
  return await GetDocumentForDeletionCoreAsync(documentId,branch,membershipId,ct);
 }

 private async Task<MedicalDocument> GetDocumentForDeletionCoreAsync(string documentId,string branch,string membershipId,CancellationToken ct)
 {
if(string.IsNullOrWhiteSpace(documentId)||string.IsNullOrWhiteSpace(branch)||string.IsNullOrWhiteSpace(membershipId))
   throw new ArgumentException("Document, branch and Membership ID are required.");
  await InitializeAsync(ct);await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="SELECT DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,DriveFileID,MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus FROM MedicalDocuments WHERE DocumentID=$id AND Branch=$branch COLLATE NOCASE AND MembershipID=$member COLLATE NOCASE AND IsDeleted=0 LIMIT 1;";
  cmd.Parameters.AddWithValue("$id",documentId);cmd.Parameters.AddWithValue("$branch",branch.Trim());cmd.Parameters.AddWithValue("$member",membershipId.Trim());
  await using var rd=await cmd.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct))throw new InvalidOperationException("The selected document is not associated with this branch and customer, or it was already deleted.");
  var document=ReadDocument(rd);
  var root=Path.GetFullPath(StorageRoot).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
  var fullPath=Path.GetFullPath(document.LocalFilePath);
  if(!fullPath.StartsWith(root,StringComparison.OrdinalIgnoreCase))
   throw new InvalidOperationException("The document path is outside the managed medical-document storage folder. Deletion was blocked.");
  return document;
 }
 public async Task DeleteLocalAsync(string documentId,string branch,string membershipId,string actorUser,CancellationToken ct=default)
 {
  await ValidateDeleteActorAsync(actorUser,branch,ct);
  await DeleteLocalCoreAsync(documentId,branch,membershipId,ct);
 }

 public async Task DeleteLocalAsync(string documentId,string branch,string membershipId,UserSession actor,CancellationToken ct=default)
 {
  ValidateDeleteActor(actor,branch);
  await DeleteLocalCoreAsync(documentId,branch,membershipId,ct);
 }

 private async Task DeleteLocalCoreAsync(string documentId,string branch,string membershipId,CancellationToken ct)
 {
if(string.IsNullOrWhiteSpace(documentId)||string.IsNullOrWhiteSpace(branch)||string.IsNullOrWhiteSpace(membershipId))
   throw new ArgumentException("Document, branch and Membership ID are required.");
  await InitializeAsync(ct);
  string? stagedPath=null;
  string? originalPath=null;
  try
  {
   await using var c=await database.OpenAsync(ct);
   await using var tx=await c.BeginTransactionAsync(ct);
   var find=c.CreateCommand();find.Transaction=(SqliteTransaction)tx;
   find.CommandText="SELECT LocalFilePath FROM MedicalDocuments WHERE DocumentID=$id AND Branch=$branch COLLATE NOCASE AND MembershipID=$member COLLATE NOCASE AND IsDeleted=0 LIMIT 1;";
   find.Parameters.AddWithValue("$id",documentId);find.Parameters.AddWithValue("$branch",branch.Trim());find.Parameters.AddWithValue("$member",membershipId.Trim());
   originalPath=(string?)await find.ExecuteScalarAsync(ct);
   if(string.IsNullOrWhiteSpace(originalPath))throw new InvalidOperationException("The selected document was not found for this branch and customer, or it was already deleted.");
   var root=Path.GetFullPath(StorageRoot).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
   var fullPath=Path.GetFullPath(originalPath);
   if(!fullPath.StartsWith(root,StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("The document path is outside the managed medical-document storage folder. Deletion was blocked.");
   if(File.Exists(fullPath))
   {
    stagedPath=fullPath+".deleting-"+Guid.NewGuid().ToString("N");
    File.Move(fullPath,stagedPath);
   }
   var update=c.CreateCommand();update.Transaction=(SqliteTransaction)tx;
   update.CommandText="UPDATE MedicalDocuments SET IsDeleted=1 WHERE DocumentID=$id AND Branch=$branch COLLATE NOCASE AND MembershipID=$member COLLATE NOCASE AND IsDeleted=0;";
   update.Parameters.AddWithValue("$id",documentId);update.Parameters.AddWithValue("$branch",branch.Trim());update.Parameters.AddWithValue("$member",membershipId.Trim());
   if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("The document changed while deletion was in progress. Refresh and try again.");
   var queue=c.CreateCommand();queue.Transaction=(SqliteTransaction)tx;
   queue.CommandText="UPDATE MedicalDocumentSyncQueue SET Status='Completed',LastError=NULL WHERE DocumentID=$id AND Operation='Upload' AND Status<>'Completed';";
   queue.Parameters.AddWithValue("$id",documentId);await queue.ExecuteNonQueryAsync(ct);
   await tx.CommitAsync(ct);
  }
  catch
  {
   if(stagedPath is not null&&File.Exists(stagedPath)&&originalPath is not null&&!File.Exists(originalPath))
    File.Move(stagedPath,originalPath);
   throw;
  }
  if(stagedPath is not null&&File.Exists(stagedPath))
  {
   try{File.Delete(stagedPath);}catch{/* DB tombstone is committed; a staged orphan can be cleaned up later. */}
  }
 }

 private static void ValidateDeleteActor(UserSession actor,string branch)
 {
  if(string.IsNullOrWhiteSpace(actor.UserId))throw new UnauthorizedAccessException("Sign in before deleting a medical document.");
  if(string.IsNullOrWhiteSpace(branch))throw new ArgumentException("A branch is required.");
  if(!string.Equals(actor.Role,"admin",StringComparison.OrdinalIgnoreCase)&&
     !string.Equals(actor.Branch,branch.Trim(),StringComparison.OrdinalIgnoreCase))
   throw new UnauthorizedAccessException("You cannot delete medical documents outside your authorized branch.");
 }
 private async Task ValidateDeleteActorAsync(string actorUser,string branch,CancellationToken ct)
 {
  if(string.IsNullOrWhiteSpace(actorUser))throw new UnauthorizedAccessException("Sign in before deleting a medical document.");
  if(string.IsNullOrWhiteSpace(branch))throw new ArgumentException("A branch is required.");
  await using var c=await database.OpenAsync(ct);
  var cmd=c.CreateCommand();
  cmd.CommandText="SELECT Role,Approval,Branch FROM Users WHERE UserId=$user COLLATE NOCASE LIMIT 1;";
  cmd.Parameters.AddWithValue("$user",actorUser.Trim());
  await using var rd=await cmd.ExecuteReaderAsync(ct);
  if(!await rd.ReadAsync(ct))throw new UnauthorizedAccessException("The signed-in user no longer exists. Sign in again.");
  var role=rd.GetString(0);var approval=rd.GetString(1);var actorBranch=rd.GetString(2);
  if(!string.Equals(approval,"approved",StringComparison.OrdinalIgnoreCase))
   throw new UnauthorizedAccessException("The user account is not approved for document deletion.");
  if(!string.Equals(role,"admin",StringComparison.OrdinalIgnoreCase)&&
     !string.Equals(actorBranch,branch.Trim(),StringComparison.OrdinalIgnoreCase))
   throw new UnauthorizedAccessException("You cannot delete medical documents outside your authorized branch.");
 }

 public async Task OpenLocalAsync(MedicalDocument document,CancellationToken ct=default)
 {
  if(!File.Exists(document.LocalFilePath))throw new FileNotFoundException("Local document is missing. Run Drive sync to retrieve it.",document.LocalFilePath);
  System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(document.LocalFilePath){UseShellExecute=true});
  await Task.CompletedTask;
 }

 public async Task ImportDownloadedAsync(string documentId,string branch,string membershipId,string documentType,string name,string mime,long size,string hash,string driveId,string localPath,CancellationToken ct=default)
 {
  if(!Guid.TryParseExact(documentId,"N",out _)||string.IsNullOrWhiteSpace(branch)||string.IsNullOrWhiteSpace(membershipId)||string.IsNullOrWhiteSpace(driveId))
   throw new ArgumentException("Remote document identity is incomplete.");
  var root=Path.GetFullPath(StorageRoot).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
  var fullPath=Path.GetFullPath(localPath);
  if(!fullPath.StartsWith(root,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Remote document path is outside managed storage.");
  await using var c=await database.OpenAsync(ct);var cmd=c.CreateCommand();
  cmd.CommandText="INSERT INTO MedicalDocuments(DocumentID,Branch,MembershipID,DocumentType,OriginalFileName,LocalFilePath,DriveFileID,MimeType,FileSize,SHA256,UploadedAt,UploadedBy,Notes,SyncStatus,IsDeleted) VALUES($id,$branch,$member,$type,$name,$path,$drive,$mime,$size,$hash,$at,'Google Drive',NULL,'Synced',0) ON CONFLICT(DocumentID) DO UPDATE SET LocalFilePath=excluded.LocalFilePath,DriveFileID=excluded.DriveFileID,SyncStatus='Synced' WHERE MedicalDocuments.IsDeleted=0;";
  cmd.Parameters.AddWithValue("$id",documentId);cmd.Parameters.AddWithValue("$branch",branch);cmd.Parameters.AddWithValue("$member",membershipId);cmd.Parameters.AddWithValue("$type",documentType);
  cmd.Parameters.AddWithValue("$name",name);cmd.Parameters.AddWithValue("$path",localPath);cmd.Parameters.AddWithValue("$drive",driveId);cmd.Parameters.AddWithValue("$mime",mime);
  cmd.Parameters.AddWithValue("$size",size);cmd.Parameters.AddWithValue("$hash",hash);cmd.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));await cmd.ExecuteNonQueryAsync(ct);
 }

 private static MedicalDocument ReadDocument(SqliteDataReader r)=>new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.GetString(7),r.GetInt64(8),r.GetString(9),r.GetString(10),r.GetString(11),r.IsDBNull(12)?null:r.GetString(12),r.GetString(13));
 private static string SafeSegment(string value)
 {
  var cleaned=string.Concat(value.Select(ch=>char.IsLetterOrDigit(ch)||ch is '-' or '_'?ch:'_')).Trim('_','.');
  if(cleaned.Length>80)cleaned=cleaned[..80];
  return string.IsNullOrWhiteSpace(cleaned)?"Unknown":cleaned;
 }
 private static string MimeFor(string ext)=>ext.ToLowerInvariant() switch{".pdf"=>"application/pdf",".png"=>"image/png",".jpg" or ".jpeg"=>"image/jpeg",_=>"application/octet-stream"};
}
