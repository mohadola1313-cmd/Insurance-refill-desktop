using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class UserManagementWindow:Window
{
 private readonly AuthService _auth;
 private readonly Database _database;
 private readonly RefillWorkspaceService _workspace;
 public UserManagementWindow(AuthService auth,Database database,RefillWorkspaceService workspace)
 {InitializeComponent();_auth=auth;_database=database;_workspace=workspace;Loaded+=async(_,_)=>await ReloadAsync();}
 private async Task ReloadAsync(){UsersGrid.ItemsSource=await _auth.GetUsersAsync();}
 private async void Refresh_Click(object sender,RoutedEventArgs e){try{await ReloadAsync();}catch(Exception ex){MessageBox.Show(ex.Message);}}
 private async Task SetSelectedAsync(bool approved)
 {
  if(UsersGrid.SelectedItem is not UserSummary user){MessageBox.Show("Select a branch account first.");return;}
  try{await _auth.SetApprovalAsync(user.UserId,approved);await ReloadAsync();}
  catch(Exception ex){MessageBox.Show(ex.Message,"User management",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
 private async void Approve_Click(object sender,RoutedEventArgs e)=>await SetSelectedAsync(true);
 private async void Reject_Click(object sender,RoutedEventArgs e)=>await SetSelectedAsync(false);
 private async void ResetPassword_Click(object sender,RoutedEventArgs e)
 {
  if(UsersGrid.SelectedItem is not UserSummary user){MessageBox.Show("Select a user first.");return;}
  try{await _auth.ResetPasswordAsync(user.UserId,ResetPasswordBox.Password);ResetPasswordBox.Clear();MessageBox.Show("Password reset. Share the temporary password securely with the user.");}
  catch(Exception ex){MessageBox.Show(ex.Message,"Password reset",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }

 private async void DeleteBranch_Click(object sender,RoutedEventArgs e)
 {
  if(UsersGrid.SelectedItem is not UserSummary user||!string.Equals(user.Role,"user",StringComparison.OrdinalIgnoreCase)||string.IsNullOrWhiteSpace(user.Branch))
  {MessageBox.Show("Select a branch account. The Admin account cannot be deleted here.","Delete branch",MessageBoxButton.OK,MessageBoxImage.Warning);return;}
  var branch=user.Branch.Trim();
  var confirm=MessageBox.Show(
   $"PERMANENTLY DELETE BRANCH: {branch}?\n\nThis disables and removes this branch's central Supabase login, then removes its local sales lines, line overrides, Follow Up, legacy follow-up rows and saved prescriptions. Other branches and shared Master/Milk references are preserved.\n\nA full database backup will be created before deletion. This action cannot be undone from the app.",
   "Confirm permanent branch deletion",MessageBoxButton.YesNo,MessageBoxImage.Stop);
  if(confirm!=MessageBoxResult.Yes)return;
  try
  {
   var backupDir=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive","Backups");
   var stamp=DateTime.Now.ToString("yyyyMMdd-HHmmss");
   var safeName=string.Concat(branch.Select(ch=>char.IsLetterOrDigit(ch)||ch=='-'||ch=='_'?ch:'_'));
   var backupPath=System.IO.Path.Combine(backupDir,$"before-delete-{safeName}-{stamp}.db");
   await _database.BackupToAsync(backupPath);
   await _auth.SetApprovalAsync(user.UserId,false);
   var removedLines=await _workspace.DeleteBranchDataAsync(branch);
   await _auth.DeleteBranchUserAsync(user.UserId);
   await ReloadAsync();
   MessageBox.Show($"Branch {branch} was deleted from this device.\nRemoved purchase lines: {removedLines:N0}\nBackup: {backupPath}\n\nThe central Google Drive branch registry is not deleted by this local operation.",
    "Branch deleted",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  catch(Exception ex){MessageBox.Show($"Branch deletion failed. No partial database deletion was committed.\n\n{ex.Message}","Delete branch",MessageBoxButton.OK,MessageBoxImage.Error);}
 }

 private async void Create_Click(object sender,RoutedEventArgs e)
 {
  try{await _auth.CreateBranchUserAsync(NewBranchBox.Text,NewPasswordBox.Password,NewContactBox.Text);NewBranchBox.Clear();NewPasswordBox.Clear();NewContactBox.Clear();await ReloadAsync();MessageBox.Show("Approved branch account created.");}
  catch(Exception ex){MessageBox.Show(ex.Message,"Create branch account",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
}