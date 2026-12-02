using System.IO;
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
 private static readonly string CredentialsPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill","google-oauth-client.json");
 private static readonly string TokenPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill","GoogleDriveToken");

 private async Task<DriveService> ConnectAsync(CancellationToken ct)
 {
  if(!File.Exists(CredentialsPath))throw new FileNotFoundException("Google Drive is not connected yet. Place your Google OAuth Desktop client JSON at: "+CredentialsPath);
  await using var stream=new FileStream(CredentialsPath,FileMode.Open,FileAccess.Read,FileShare.Read);
  var secrets=GoogleClientSecrets.FromStream(stream);
  var credential=await GoogleWebAuthorizationBroker.AuthorizeAsync(secrets.Secrets,Scopes,"insurance-refill-desktop",ct,new FileDataStore(TokenPath,true));
  return new DriveService(new BaseClientService.Initializer{HttpClientInitializer=credential,ApplicationName="Insurance Refill Desktop Medical Documents"});
 }

 public async Task<int> UploadPendingAsync(CancellationToken ct=default)
 {
  var drive=await ConnectAsync(ct);var pending=await documents.GetPendingUploadsAsync(ct);var uploaded=0;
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

 public async Task DeleteAsync(MedicalDocument document,string userRole,CancellationToken ct=default)
 {
  if(!string.Equals(userRole,"admin",StringComparison.OrdinalIgnoreCase))throw new UnauthorizedAccessException("Only an administrator can delete medical documents.");
  if(!string.IsNullOrWhiteSpace(document.DriveFileId))
  {
   var drive=await ConnectAsync(ct);
   await drive.Files.Delete(document.DriveFileId).ExecuteAsync(ct);
  }
  await documents.DeleteLocalAsync(document.DocumentId,document.Branch,document.MembershipId,userRole,ct);
 }

 public async Task<int> DownloadRemoteAsync(CancellationToken ct=default)
 {
  var drive=await ConnectAsync(ct);var list=drive.Files.List();list.Q=" '"+RootFolderId+"' in parents and trashed=false";
  list.PageSize=1000;list.Fields="files(id,name,mimeType,size,appProperties),nextPageToken";
  var remote=await list.ExecuteAsync(ct);var count=0;
  foreach(var file in remote.Files??[])
  {
   ct.ThrowIfCancellationRequested();
   var props=file.AppProperties;
   if(props is null||!props.TryGetValue("documentId",out var id)||!props.TryGetValue("membershipId",out var member))continue;
   var branch=GetProp(props,"branch","");var type=GetProp(props,"documentType","Other");
   var name=GetProp(props,"originalName",file.Name);var ext=Path.GetExtension(name);
   if(!new[]{".pdf",".jpg",".jpeg",".png"}.Contains(ext,StringComparer.OrdinalIgnoreCase))continue;
   var folder=Path.Combine(documents.StorageRoot,Safe(branch),Safe(member));Directory.CreateDirectory(folder);
   var local=Path.Combine(folder,id+ext.ToLowerInvariant());
   if(!System.IO.File.Exists(local))
   {
    await using var output=new FileStream(local,FileMode.Create,FileAccess.Write,FileShare.None);
    await drive.Files.Get(file.Id).DownloadAsync(output,ct);
   }
   await documents.ImportDownloadedAsync(id,branch,member,type,name,file.MimeType??"application/octet-stream",file.Size??new FileInfo(local).Length,GetProp(props,"sha256",""),file.Id,local,ct);count++;
  }
  return count;
 }

 public async Task<int> SyncAsync(CancellationToken ct=default)
 {
  var downloaded=await DownloadRemoteAsync(ct);
  var uploaded=await UploadPendingAsync(ct);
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
