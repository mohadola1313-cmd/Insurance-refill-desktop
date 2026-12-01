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
 private IReadOnlyList<MedicalDocument> _items=[];
 public MedicalDocumentsWindow(Database database,string user,string branch)
 {
  InitializeComponent();_documents=new MedicalDocumentsService(database);_drive=new GoogleDriveMedicalSync(_documents);_user=user;_branch=branch;
  BranchBox.Text=branch;BranchBox.IsReadOnly=!string.IsNullOrWhiteSpace(branch);DocumentTypeBox.ItemsSource=new[]{"Prescription","Medical Report","Lab Report","Other"};DocumentTypeBox.SelectedIndex=0;
  Loaded+=async(_,_)=>await RefreshAsync();
 }
 private async Task RefreshAsync(string? query=null)
 {
  try{await _documents.InitializeAsync();_items=await _documents.SearchAsync(query??SearchBox.Text);DocumentsGrid.ItemsSource=_items;StatusText.Text=$"{_items.Count:N0} medical document(s) available locally. Storage: {_documents.StorageRoot}";}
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
    var uploaded=await _drive.UploadPendingAsync();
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
  if(DocumentsGrid.SelectedItem is not MedicalDocument doc){StatusText.Text="Select a document first.";return;}
  try{await _documents.OpenLocalAsync(doc);}
  catch(Exception ex){StatusText.Text=ex.Message;}
 }
 private async void Sync_Click(object sender,RoutedEventArgs e)
 {
  try
  {
   StatusText.Text="Connecting to Google Drive and synchronizing...";
   var count=await _drive.SyncAsync();await RefreshAsync(SearchBox.Text);
   StatusText.Text=$"Google Drive sync finished. {count:N0} remote downloads/uploads processed.";
  }
  catch(Exception ex){StatusText.Text="Google Drive sync is not ready: "+ex.Message;}
 }
}
