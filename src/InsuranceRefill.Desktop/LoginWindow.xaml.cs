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
 public LoginWindow(AuthService auth){InitializeComponent();_auth=auth;LoginAppVersionText.Text=$"Version {DesktopUpdateService.GetInstalledVersion()}";UserIdBox.Focus();}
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
 private async void CheckForUpdates_Click(object sender,RoutedEventArgs e)
 {
  CheckUpdatesButton.IsEnabled=false;
  UpdateStatusText.Text="Checking for a published update...";
  try
  {
   var service=new DesktopUpdateService();
   var installedVersion=DesktopUpdateService.GetInstalledVersion();
   var package=await service.CheckAndDownloadAsync(installedVersion,
    new Progress<string>(message=>UpdateStatusText.Text=message));
   if(package is null)
   {
    UpdateStatusText.Text=$"You are using the latest version ({installedVersion}).";
    return;
   }
   var answer=MessageBox.Show(
    $"Version {package.Version} is available. The update package has been downloaded and verified.\n\nThe application will close, request Windows permission if needed, apply the update, and restart. Your local database and settings will not be changed.\n\nContinue?",
    "Application update",MessageBoxButton.YesNo,MessageBoxImage.Information);
   if(answer!=MessageBoxResult.Yes)
   {
    UpdateStatusText.Text="Update downloaded. No application files were changed.";
    return;
   }
   service.LaunchUpdater(package);
   UpdateStatusText.Text="Starting the updater...";
   Application.Current.Shutdown();
  }
  catch(System.ComponentModel.Win32Exception ex) when(ex.NativeErrorCode==1223)
  {
   UpdateStatusText.Text="Update cancelled.";
   MessageBox.Show("Windows permission was cancelled. The current application version remains unchanged.",
    "Update cancelled",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  catch(Exception ex)
  {
   UpdateStatusText.Text="Update check failed.";
   MessageBox.Show(ex.Message,"Application update",MessageBoxButton.OK,MessageBoxImage.Warning);
  }
  finally
  {
   if(Application.Current?.MainWindow?.IsVisible!=false)CheckUpdatesButton.IsEnabled=true;
  }
 }
}