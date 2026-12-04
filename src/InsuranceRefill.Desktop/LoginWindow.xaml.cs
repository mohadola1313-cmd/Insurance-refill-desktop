using System.Windows;
using InsuranceRefill.Core;
namespace InsuranceRefill.Desktop;
public partial class LoginWindow:Window
{
 private readonly AuthService _auth;
 private readonly Database _database;
 public UserSession? Session{get;private set;}
 public FirebaseIdentity? CloudIdentity{get;private set;}
 public string PasswordForCloud{get;private set;}="";
 public void ClearCloudPassword(){PasswordForCloud="";PasswordBox.Clear();}
 public LoginWindow(AuthService auth,Database database){InitializeComponent();_auth=auth;_database=database;UserIdBox.Focus();}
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
 private void Register_Click(object sender,RoutedEventArgs e){var w=new RegisterBranchWindow(_auth,_database){Owner=this};w.ShowDialog();}

 private int _updateCheckInProgress;

 private async Task SetUpdateStatusAsync(string message)
 {
  await Dispatcher.InvokeAsync(() =>
  {
   UpdateStatusText.Text=message;
   UpdateStatusText.UpdateLayout();
  },System.Windows.Threading.DispatcherPriority.Render);
 }

 private async void CheckForUpdates_Click(object sender,RoutedEventArgs e)
 {
  if(System.Threading.Interlocked.Exchange(ref _updateCheckInProgress,1)==1)return;
  CheckUpdatesButton.IsEnabled=false;
  using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
  var logPath=DesktopUpdateService.GetUpdateLogPath();
  DesktopUpdateService.WriteUpdateLog("UI: Check for updates clicked.");
  try
  {
   await SetUpdateStatusAsync("Checking for a published update...");
   await Task.Delay(100);
   var service=new DesktopUpdateService();
   var installedVersion=DesktopUpdateService.GetInstalledVersion();
   DesktopUpdateService.WriteUpdateLog($"UI: Installed version is {installedVersion}.");
   var progress=new Progress<string>(message =>
   {
    UpdateStatusText.Text=message;
    DesktopUpdateService.WriteUpdateLog("Progress: "+message);
   });
   var package=await service.CheckAndDownloadAsync(installedVersion,progress,timeout.Token);
   if(package is null)
   {
    await SetUpdateStatusAsync($"You are using the latest version ({installedVersion}).");
    DesktopUpdateService.WriteUpdateLog("Result: already on latest version.");
    MessageBox.Show($"Your application is up to date.\n\nInstalled version: {installedVersion}",
     "No update available",MessageBoxButton.OK,MessageBoxImage.Information);
    return;
   }
   DesktopUpdateService.WriteUpdateLog($"Result: update {package.Version} downloaded and verified.");
   await SetUpdateStatusAsync($"Version {package.Version} is ready to install.");
   var answer=MessageBox.Show(
    $"Version {package.Version} is available. The update package has been downloaded and verified.\n\nThe application will close, request Windows permission if needed, apply the update, and restart. Your local database and settings will not be changed.\n\nContinue?",
    "Application update",MessageBoxButton.YesNo,MessageBoxImage.Information);
   if(answer!=MessageBoxResult.Yes)
   {
    await SetUpdateStatusAsync("Update downloaded. No application files were changed.");
    DesktopUpdateService.WriteUpdateLog("User declined to install the downloaded update.");
    return;
   }
   await SetUpdateStatusAsync("Starting the updater...");
   DesktopUpdateService.WriteUpdateLog("UI: handing off the verified patch to the elevated update launcher.");
   service.LaunchUpdater(package);
   DesktopUpdateService.WriteUpdateLog("UI: updater launcher started; requesting application shutdown.");
   Application.Current.Shutdown();
  }
  catch(OperationCanceledException) when(timeout.IsCancellationRequested)
  {
   const string message="Update check timed out after 30 seconds. Check your internet connection and try again.";
   await SetUpdateStatusAsync("Update check timed out. See diagnostic log.");
   DesktopUpdateService.WriteUpdateLog("TIMEOUT: Update check exceeded 30 seconds.");
   MessageBox.Show(message+$"\n\nDiagnostic log:\n{logPath}",
    "Update check timed out",MessageBoxButton.OK,MessageBoxImage.Warning);
  }
  catch(System.ComponentModel.Win32Exception ex) when(ex.NativeErrorCode==1223)
  {
   await SetUpdateStatusAsync("Update cancelled.");
   DesktopUpdateService.WriteUpdateLog("Windows elevation was cancelled: "+ex);
   MessageBox.Show("Windows permission was cancelled. The current application version remains unchanged.",
    "Update cancelled",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  catch(Exception ex)
  {
   await SetUpdateStatusAsync("Update check failed. See diagnostic log.");
   DesktopUpdateService.WriteUpdateLog("ERROR: "+ex);
   MessageBox.Show(ex.Message+$"\n\nDiagnostic log:\n{logPath}",
    "Application update",MessageBoxButton.OK,MessageBoxImage.Warning);
  }
  finally
  {
   System.Threading.Interlocked.Exchange(ref _updateCheckInProgress,0);
   if(IsVisible)CheckUpdatesButton.IsEnabled=true;
   DesktopUpdateService.WriteUpdateLog("UI: Update check handler finished.");
  }
 }
}