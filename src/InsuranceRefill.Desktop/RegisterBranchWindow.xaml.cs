using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class RegisterBranchWindow:Window
{
 private readonly AuthService _auth;
 public RegisterBranchWindow(AuthService auth){InitializeComponent();_auth=auth;}
 private async void Submit_Click(object sender,RoutedEventArgs e)
 {
  try{await _auth.RegisterBranchAsync(BranchBox.Text,PasswordBox.Password,ConfirmPasswordBox.Password,ContactBox.Text);MessageBox.Show("Registration submitted. An Admin must approve this branch before sign-in.","Registration",MessageBoxButton.OK,MessageBoxImage.Information);Close();}
  catch(Exception ex){MessageBox.Show(ex.Message,"Registration",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
}