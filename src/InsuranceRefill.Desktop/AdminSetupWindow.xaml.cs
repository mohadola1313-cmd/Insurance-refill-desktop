using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class AdminSetupWindow:Window
{
 private readonly AuthService _auth;
 public bool Completed{get;private set;}
 public AdminSetupWindow(AuthService auth){InitializeComponent();_auth=auth;}
 private async void Create_Click(object sender,RoutedEventArgs e)
 {
  try{await _auth.CreateInitialAdminAsync(UserIdBox.Text,PasswordBox.Password,ConfirmPasswordBox.Password,ContactBox.Text,BootstrapSecretBox.Password);Completed=true;DialogResult=true;Close();}
  catch(Exception ex){MessageBox.Show(ex.Message,"Admin setup",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
}