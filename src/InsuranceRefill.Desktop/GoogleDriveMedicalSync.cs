using System.IO;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using InsuranceRefill.Core;

namespace InsuranceRefill.Desktop;

public sealed class GoogleDriveMedicalSync(MedicalDocumentsService documents)
{
 public const string RootFolderId="1nQRyCCyC8IS7oUwiTv073dQFcIJZ4MhL";
 private static readonly string[] Scopes=[DriveService.Scope.Drive];
 private static readonly string CredentialsPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive","google-oauth-client.json");
 private static readonly string TokenPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive","GoogleDriveToken");

 private async Task<DriveService> ConnectAsync(CancellationToken ct)
 {
  if(!File.Exists(CredentialsPath))throw new FileNotFoundException("Google Drive is not connected yet. Place your Google OAuth Desktop client JSON at: "+CredentialsPath);
  await using var stream=new FileStream(CredentialsPath,FileMode.Open,FileAccess.Read,FileShare.Read);
  var secrets=GoogleClientSecrets.FromStream(stream);
  var credential=await GoogleWebAuthorizationBroker.AuthorizeAsync(secrets.Secrets,Scopes,"insurance-refill-desktop",ct,new FileDataStore(TokenPath,true));
  return new DriveService(new BaseClientService.Initializer{HttpClientInitializer=credential,ApplicationName="Insurance Refill Desktop Medical Documents"});
 }

 public async Task<int> UploadPendingAsync(string branch,CancellationToken ct=default)
 {
  var drive=await ConnectAsync(ct);var pending=await documents.GetPendingUploadsAsync(branch,ct);var uploaded=0;
  foreach(var doc in pending)
  {
   ct.ThrowIfCancellationRequested();
   try
   {
    var metadata=new Google.Apis.Drive.v3.Data.File
    {
     Name=$"{doc.Branch}_{doc.MembershipId}_{doc.DocumentId}_{Path.GetFileName(doc.OriginalFileName)}",
     Parents=[RootFolderId],
     MimeType=doc.MimeType,
     AppProperties=new Dictionary<string,string>{{"documentId",doc.DocumentId},{"membershipId",doc.MembershipId},{"branch",doc.Branch},{"documentType",doc.DocumentType},{"sha256",doc.Sha256},{"originalName",doc.OriginalFileName}}
    };
    await using var file=new FileStream(doc.LocalFilePath,FileMode.Open,FileAccess.Read,FileShare.Read);
    var request=drive.Files.Create(metadata,file,doc.MimeType);request.Fields="id,name,appProperties";await request.UploadAsync(ct);
    if(request.ResponseBody?.Id is null)throw new InvalidOperationException("Google Drive did not return a file ID.");
    await documents.MarkUploadedAsync(doc.DocumentId,request.ResponseBody.Id,ct);uploaded++;
   }
   catch(Exception ex){await documents.MarkRetryAsync(doc.DocumentId,ex.Message,ct);}
  }
  return uploaded;
 }

 public Task DeleteAsync(MedicalDocument document,string actorUser,CancellationToken ct=default) =>
  DeleteCoreAsync(document,actorUser,null,ct);

 public Task DeleteAsync(MedicalDocument document,UserSession actor,CancellationToken ct=default) =>
  DeleteCoreAsync(document,actor.UserId,actor,ct);

 private async Task DeleteCoreAsync(MedicalDocument document,string actorUser,UserSession? actor,CancellationToken ct)
 {
  var verified=actor is null
   ?await documents.GetDocumentForDeletionAsync(document.DocumentId,document.Branch,document.MembershipId,actorUser,ct)
   :await documents.GetDocumentForDeletionAsync(document.DocumentId,document.Branch,document.MembershipId,actor,ct);
  if(!string.IsNullOrWhiteSpace(verified.DriveFileId))
  {
   var drive=await ConnectAsync(ct);
   try
   {
    var get=drive.Files.Get(verified.DriveFileId);get.Fields="id,parents,appProperties,trashed";
    var cloud=await get.ExecuteAsync(ct);
    var props=cloud.AppProperties;
    if(cloud.Trashed==true||cloud.Parents?.Contains(RootFolderId)!=true||
       props is null||
       !props.TryGetValue("documentId",out var cloudDocumentId)||cloudDocumentId!=verified.DocumentId||
       !props.TryGetValue("membershipId",out var cloudMember)||!string.Equals(cloudMember,verified.MembershipId,StringComparison.OrdinalIgnoreCase)||
       !props.TryGetValue("branch",out var cloudBranch)||!string.Equals(cloudBranch,verified.Branch,StringComparison.OrdinalIgnoreCase))
     throw new UnauthorizedAccessException("The Google Drive file identity or branch metadata does not match the selected medical document. Cloud deletion was blocked.");
    await drive.Files.Delete(verified.DriveFileId).ExecuteAsync(ct);
   }
   catch(GoogleApiException ex) when(ex.HttpStatusCode==System.Net.HttpStatusCode.NotFound)
   {
    // A previous attempt may have deleted the cloud copy before local finalization.
   }
  }
  if(actor is null)
   await documents.DeleteLocalAsync(verified.DocumentId,verified.Branch,verified.MembershipId,actorUser,ct);
  else
   await documents.DeleteLocalAsync(verified.DocumentId,verified.Branch,verified.MembershipId,actor,ct);
 }

 public async Task<int> DownloadRemoteAsync(string branch,CancellationToken ct=default)
 {
  if(string.IsNullOrWhiteSpace(branch))throw new ArgumentException("An authorized branch is required for medical-document synchronization.");
  var drive=await ConnectAsync(ct);var count=0;string? pageToken=null;
  do
  {
   var list=drive.Files.List();list.Q="'"+RootFolderId+"' in parents and trashed=false";
   list.PageSize=1000;list.PageToken=pageToken;list.Fields="files(id,name,mimeType,size,parents,appProperties,trashed),nextPageToken";
   var remote=await list.ExecuteAsync(ct);
   foreach(var file in remote.Files??[])
   {
    ct.ThrowIfCancellationRequested();
    var props=file.AppProperties;
    if(file.Trashed==true||props is null||
       !props.TryGetValue("documentId",out var id)||!Guid.TryParseExact(id,"N",out _)||
       !props.TryGetValue("membershipId",out var member)||string.IsNullOrWhiteSpace(member)||
       !props.TryGetValue("branch",out var remoteBranch)||
       !string.Equals(remoteBranch,branch.Trim(),StringComparison.OrdinalIgnoreCase))continue;
    var type=GetProp(props,"documentType","Other");
    var name=GetProp(props,"originalName",file.Name);var ext=Path.GetExtension(name);
    if(!new[]{".pdf",".jpg",".jpeg",".png"}.Contains(ext,StringComparer.OrdinalIgnoreCase))continue;
    if(file.Size is >25L*1024*1024)continue;
    var folder=Path.Combine(documents.StorageRoot,Safe(remoteBranch),Safe(member));Directory.CreateDirectory(folder);
    var local=Path.Combine(folder,id+ext.ToLowerInvariant());
    if(!System.IO.File.Exists(local))
    {
     await using var output=new FileStream(local,FileMode.CreateNew,FileAccess.Write,FileShare.None);
     await drive.Files.Get(file.Id).DownloadAsync(output,ct);
    }
    var actualSize=new FileInfo(local).Length;
    if(actualSize==0||actualSize>25L*1024*1024)
    {if(System.IO.File.Exists(local))System.IO.File.Delete(local);continue;}
    var expectedHash=GetProp(props,"sha256","");
    if(!string.IsNullOrWhiteSpace(expectedHash))
    {
     await using var input=new FileStream(local,FileMode.Open,FileAccess.Read,FileShare.Read);
     var actualHash=Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(input,ct));
     if(!string.Equals(actualHash,expectedHash,StringComparison.OrdinalIgnoreCase))
     {System.IO.File.Delete(local);continue;}
    }
    await documents.ImportDownloadedAsync(id,remoteBranch,member,type,name,file.MimeType??"application/octet-stream",actualSize,expectedHash,file.Id,local,ct);count++;
   }
   pageToken=remote.NextPageToken;
  }while(!string.IsNullOrWhiteSpace(pageToken));
  return count;
 }

 public async Task<int> SyncAsync(string branch,CancellationToken ct=default)
 {
  var downloaded=await DownloadRemoteAsync(branch,ct);
  var uploaded=await UploadPendingAsync(branch,ct);
  return downloaded+uploaded;
 }
 private static string GetProp(IDictionary<string,string> values,string key,string fallback)=>values.TryGetValue(key,out var value)?value:fallback;
 private static string Safe(string value)
 {
  var cleaned=string.Concat(value.Select(ch=>char.IsLetterOrDigit(ch)||ch is '-' or '_'?ch:'_')).Trim('_','.');
  if(cleaned.Length>80)cleaned=cleaned[..80];
  return string.IsNullOrWhiteSpace(cleaned)?"Unknown":cleaned;
 }
}
