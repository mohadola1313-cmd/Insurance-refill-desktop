using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class UserManagementWindow:Window
{
 private readonly AuthService _auth;
 public UserManagementWindow(AuthService auth){InitializeComponent();_auth=auth;Loaded+=async(_,_)=>await ReloadAsync();}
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
 private async void Create_Click(object sender,RoutedEventArgs e)
 {
  try{await _auth.CreateBranchUserAsync(NewBranchBox.Text,NewPasswordBox.Password,NewContactBox.Text);NewBranchBox.Clear();NewPasswordBox.Clear();NewContactBox.Clear();await ReloadAsync();MessageBox.Show("Approved branch account created.");}
  catch(Exception ex){MessageBox.Show(ex.Message,"Create branch account",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
}