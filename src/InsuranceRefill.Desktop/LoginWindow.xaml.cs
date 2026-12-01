using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class LoginWindow:Window
{
 private readonly AuthService _auth;
 public UserSession? Session{get;private set;}
 public LoginWindow(AuthService auth){InitializeComponent();_auth=auth;UserIdBox.Focus();}
 private async void Login_Click(object sender,RoutedEventArgs e)
 {
  try{Session=await _auth.LoginAsync(UserIdBox.Text,PasswordBox.Password);DialogResult=true;Close();}
  catch(Exception ex){MessageBox.Show(ex.Message,"Sign in",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
 private void Register_Click(object sender,RoutedEventArgs e){var w=new RegisterBranchWindow(_auth){Owner=this};w.ShowDialog();}
}