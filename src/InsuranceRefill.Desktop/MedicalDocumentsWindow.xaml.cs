using System.Windows;
using System.Windows.Controls;
using InsuranceRefill.Core;
using Microsoft.Win32;

namespace InsuranceRefill.Desktop;

public partial class MedicalDocumentsWindow : Window
{
 private readonly MedicalDocumentsService _documents;
 private readonly GoogleDriveMedicalSync _drive;
 private readonly string _user;
 private readonly string _branch;
 private readonly string? _membershipId;
 private readonly AuthService? _authService;
 private readonly UserSession? _session;
 private readonly bool _viewOnly;
 private bool CanDelete=>_authService is not null&&_session is not null;
 private IReadOnlyList<MedicalDocument> _items=[];
 public MedicalDocumentsWindow(Database database,string user,string branch,string? membershipId=null,bool viewOnly=false,AuthService? authService=null,UserSession? session=null)
 {
  InitializeComponent();_documents=new MedicalDocumentsService(database);_drive=new GoogleDriveMedicalSync(_documents);_user=user;_branch=branch;_authService=authService;_session=session;_membershipId=string.IsNullOrWhiteSpace(membershipId)?null:membershipId.Trim();_viewOnly=viewOnly;
  BranchBox.Text=branch;BranchBox.IsReadOnly=true;MembershipIdBox.Text=_membershipId??"";MembershipIdBox.IsReadOnly=_membershipId is not null;
  DocumentTypeBox.ItemsSource=new[]{"Prescription","Medical Report","Lab Report","Other"};DocumentTypeBox.SelectedIndex=0;
  SearchBox.Visibility=_membershipId is null?Visibility.Visible:Visibility.Collapsed;
  if(_membershipId is not null)SearchDocumentsButton.Visibility=Visibility.Collapsed;
  if(_viewOnly){UploadDocumentButton.Visibility=Visibility.Collapsed;SyncDriveButton.Visibility=Visibility.Collapsed;DocumentTypeBox.IsEnabled=false;NotesBox.IsEnabled=false;Title="View Saved Medical Documents";}
  var deleteColumn=DocumentsGrid.Columns.FirstOrDefault(column=>string.Equals(column.Header?.ToString(),"Delete",StringComparison.Ordinal));
  if(deleteColumn is not null)deleteColumn.Visibility=CanDelete?Visibility.Visible:Visibility.Collapsed;
  Loaded+=async(_,_)=>await RefreshAsync();
 }
 private async Task RefreshAsync(string? query=null)
 {
  try{await _documents.InitializeAsync();_items=_membershipId is null?await _documents.SearchAsync(query??SearchBox.Text,_branch):await _documents.SearchForMemberAsync(_membershipId,_branch);DocumentsGrid.ItemsSource=_items;StatusText.Text=$"{_items.Count:N0} medical document(s) for this branch/customer. Storage: {_documents.StorageRoot}";}
  catch(Exception ex){StatusText.Text="Could not load medical documents: "+ex.Message;}
 }
 private async void Upload_Click(object sender,RoutedEventArgs e)
 {
  if(string.IsNullOrWhiteSpace(MembershipIdBox.Text)){StatusText.Text="Enter Membership ID.";return;}
  if(string.IsNullOrWhiteSpace(BranchBox.Text)){StatusText.Text="Enter branch code.";return;}
  var dialog=new OpenFileDialog{Filter="Medical documents|*.jpg;*.jpeg;*.png;*.pdf",Multiselect=false,Title="Select prescription or medical report"};
  if(dialog.ShowDialog()!=true)return;
  try
  {
   var doc=await _documents.UploadLocalAsync(dialog.FileName,MembershipIdBox.Text.Trim(),BranchBox.Text.Trim(),DocumentTypeBox.SelectedItem as string??"Other",_user,NotesBox.Text);
   StatusText.Text="Saved locally. Starting Google Drive upload...";
   try
   {
    var uploaded=await _drive.UploadPendingAsync(_branch);
    await RefreshAsync(MembershipIdBox.Text.Trim());DocumentsGrid.SelectedItem=_items.FirstOrDefault(x=>x.DocumentId==doc.DocumentId);
    StatusText.Text=uploaded>0?"Saved locally and uploaded to Google Drive.":"Saved locally. Cloud upload is pending.";
   }
   catch(Exception cloudError)
   {
    await RefreshAsync(MembershipIdBox.Text.Trim());DocumentsGrid.SelectedItem=_items.FirstOrDefault(x=>x.DocumentId==doc.DocumentId);
    StatusText.Text="Saved locally; Google Drive upload is pending. "+cloudError.Message;
   }
  }
  catch(Exception ex){StatusText.Text="Upload failed: "+ex.Message;}
 }
 private async void Search_Click(object sender,RoutedEventArgs e)=>await RefreshAsync(SearchBox.Text);
 private async void Search_TextChanged(object sender,TextChangedEventArgs e)
 {
  if(IsLoaded)await RefreshAsync(SearchBox.Text);
 }
 private async void Open_Click(object sender,RoutedEventArgs e)
 {
  var doc=(sender as Button)?.Tag as MedicalDocument ?? DocumentsGrid.SelectedItem as MedicalDocument;
  if(doc is null){StatusText.Text="Select a document first.";return;}
  try{await _documents.OpenLocalAsync(doc);}
  catch(Exception ex){StatusText.Text=ex.Message;}
 }
 private async void Delete_Click(object sender,RoutedEventArgs e)
 {
  if(!CanDelete){StatusText.Text="Sign in before deleting a medical document.";return;}
  if((sender as Button)?.Tag is not MedicalDocument doc){StatusText.Text="The selected document row is invalid. Refresh and try again.";return;}
  var message=$"Permanently delete '{doc.OriginalFileName}' for Membership ID {doc.MembershipId} in branch {doc.Branch}?\n\nThe Google Drive copy (if present) and the managed local file will be deleted. This cannot be undone.";
  var confirm=MessageBox.Show(this,message,"Confirm medical document deletion",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No);
  if(confirm!=MessageBoxResult.Yes)return;
  try
  {
   StatusText.Text="Deleting the selected document from Google Drive and local storage...";
   if(_authService is null||_session is null)throw new UnauthorizedAccessException("A verified central identity session is required.");
   await _authService.ValidateSessionAsync();
   await _drive.DeleteAsync(doc,_session);
   await RefreshAsync(_membershipId is null?SearchBox.Text:null);
   StatusText.Text="Deleted the selected document from managed storage and Google Drive (when a cloud copy existed).";
  }
  catch(Exception ex)
  {
   StatusText.Text="Deletion failed. The local document record was retained. "+ex.Message;
   await RefreshAsync(_membershipId is null?SearchBox.Text:null);
  }
 }
 private async void Sync_Click(object sender,RoutedEventArgs e)
 {
  try
  {
   StatusText.Text="Connecting to Google Drive and synchronizing...";
   var count=await _drive.SyncAsync(_branch);await RefreshAsync(SearchBox.Text);
   StatusText.Text=$"Google Drive sync finished. {count:N0} remote downloads/uploads processed.";
  }
  catch(Exception ex){StatusText.Text="Google Drive sync is not ready: "+ex.Message;}
 }
}
