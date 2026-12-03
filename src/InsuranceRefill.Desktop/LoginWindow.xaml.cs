using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class LoginWindow:Window
{
 private readonly AuthService _auth;
 public UserSession? Session{get;private set;}
 public FirebaseIdentity? CloudIdentity{get;private set;}
 public string PasswordForCloud{get;private set;}="";
 public void ClearCloudPassword(){PasswordForCloud="";PasswordBox.Clear();}
 public LoginWindow(AuthService auth){InitializeComponent();_auth=auth;UserIdBox.Focus();}
 private async void Login_Click(object sender,RoutedEventArgs e)
 {
  var password=PasswordBox.Password;
  try
  {
   try{Session=await _auth.LoginAsync(UserIdBox.Text,password);}
   catch(Exception localError)
   {
    try
    {
     var options=FirebaseDesktopOptions.Load();
     var firebase=new FirebaseRestClient(options);
     CloudIdentity=await firebase.AuthenticateLocalUserAsync(UserIdBox.Text.Trim(),password);
     Session=await _auth.UpdateLocalCredentialFromCloudAsync(
       UserIdBox.Text.Trim(),password,CloudIdentity.Role,CloudIdentity.Branch);
    }
    catch(Exception cloudError)
    {
     CloudIdentity=null;
     throw new InvalidOperationException($"{localError.Message} Central account verification also failed: {cloudError.Message}",cloudError);
    }
   }
   PasswordForCloud=password;PasswordBox.Clear();DialogResult=true;Close();
  }
  catch(Exception ex){MessageBox.Show(ex.Message,"Sign in",MessageBoxButton.OK,MessageBoxImage.Warning);}
 }
 private void Register_Click(object sender,RoutedEventArgs e){var w=new RegisterBranchWindow(_auth){Owner=this};w.ShowDialog();}
}