using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Globalization;
using System.IO;
using System.Windows;
using InsuranceRefill.Core;
using ClosedXML.Excel;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Microsoft.Win32;

namespace InsuranceRefill.Desktop;

public partial class MainWindow : Window
{
 private sealed record InvoiceCardSummary(string InvoiceKey,string MembershipId,string LoyaltyName,string LoyaltyPhone,string DueDate,string Status,string Action,string Notes,decimal SumPreNetValue,bool HasModifiedDueDate,string InvoiceColor,string NphiesPayerCode)
 {
  public IReadOnlyList<string> AvailableActions=>RefillWorkspaceService.Actions;
  public DateTime? DueDateValue=>DateOnly.TryParseExact(DueDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)?date.ToDateTime(TimeOnly.MinValue):null;
 }
 private sealed record ConclusionSummary(string InvoiceKey,string MembershipId,string LoyaltyPhone,string LoyaltyName,string LastPurchaseDay,string DueDate,decimal SumPreNetValue,string Status,string Notes,string Action,bool HasModifiedDueDate,string InvoiceColor,string NphiesPayerCode);
 private readonly ExcelImportService _excel=new();
 private readonly MasterWorkbookReader _masterReader=new();
 private readonly LegacyFollowUpWorkbookReader _legacyFollowUpReader=new();
 private readonly List<IncomingSaleRow> _selectedRows=new();
 private readonly List<string> _pendingSalesFiles=new();
 private Database? _database;
 private MasterManagerService? _masterManager;
 private MilkManagerService? _milkManager;
 private ImportValidator? _validator;
 private ImportEngineService? _importEngine;
 private RefillWorkspaceService? _workspace;
 private LegacyFollowUpMigrationService? _legacyMigration;
 private AuthService? _authService;
 private UserSession? _session;
 private IReadOnlyList<MasterCode>? _pendingMaster;
 private string? _pendingMasterPath;
 private string? _activeInvoiceKey;
 private List<InvoiceCardSummary> _allCards=[];
 private BranchCloudSnapshotService? _branchCloud;
 private FirebaseRestClient? _firebaseClient;
 private FirebaseIdentity? _cloudIdentity;
 private DateTimeOffset _cloudIdentityExpiresAt;
 private string? _cloudAuthError;
 private BranchCloudSnapshotInfo? _remoteBranchSnapshot;
 private readonly ExploreSnapshot _exploreSnapshot=new();
 private readonly HashSet<string> _snapshotCompleteInvoices=new(StringComparer.Ordinal);
 private List<PurchaseLineView> _visibleExploreRows=[];
 private string? _snapshotFromDate;
 private string? _snapshotToDate;
 private string? _snapshotBranch;
 private bool _isMemberSearchView;
 private int _cardsPageIndex;
 private const int CardsPerPage=3;
 private int _milkCount;
 private bool _settingBranchScope;
 private System.Windows.Threading.DispatcherTimer? _driveBackupTimer;
 private string CurrentUser=>_session?.UserId??Environment.UserName;
 private string? CurrentBranchScope
 {
  get
  {
   var selected=BranchScopeComboBox.SelectedItem as string;
   if(_session?.Role=="admin"&&string.Equals(selected,"All Branches",StringComparison.Ordinal))return null;
   return selected??_session?.Branch;
  }
 }

 public MainWindow()
 {
  InitializeComponent();
  Loaded+=MainWindow_Loaded;
  Closed+=(_,_)=>_driveBackupTimer?.Stop();
  FollowUpActionComboBox.ItemsSource=new[]{""}.Concat(RefillWorkspaceService.Actions).ToList();
  FollowUpActionComboBox.SelectedIndex=0;
 }

 private async void MainWindow_Loaded(object sender,RoutedEventArgs e)
 {
  try
  {
   MonthTextBox.Text=DateTime.Today.ToString("yyyy-MM",CultureInfo.InvariantCulture);
   DashboardMonthTextBox.Text=MonthTextBox.Text;
   AppVersionText.Text=DesktopUpdateService.GetInstalledVersion();
   var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive");
   _database=new Database(Path.Combine(folder,"insurance-refill.db"));
   await _database.InitializeAsync();
   var localCentralVersion=await GoogleDriveCentralReferenceSyncService.GetLocalVersionAsync(_database);
   CentralReferenceVersionText.Text=string.IsNullOrWhiteSpace(localCentralVersion)?"Not synced":localCentralVersion;
   DatabaseLocationText.Text=_database.DatabasePath;
   _authService=new AuthService(_database);
   if(!await _authService.HasAdminAsync())
   {
    var setup=new AdminSetupWindow(_authService){Owner=this};
    if(setup.ShowDialog()!=true||!setup.Completed){Close();return;}
   }
   var login=new LoginWindow(_authService,_database){Owner=this};
   if(login.ShowDialog()!=true||login.Session is null){Close();return;}
   _session=login.Session;
   // Expand the main workspace only after successful sign-in; keep the normal Windows title bar and taskbar.
   WindowState=WindowState.Maximized;
   var localLoginPassword=login.PasswordForCloud;
   login.ClearCloudPassword();
   try
   {
    var firebaseOptions=FirebaseDesktopOptions.Load();
    _firebaseClient=new FirebaseRestClient(firebaseOptions);
    var localCredentials=await _authService.GetCloudCredentialsAsync();
    var bootstrapAdmin=string.Equals(_session.Role,"admin",StringComparison.OrdinalIgnoreCase)
      ?localCredentials.FirstOrDefault(x=>string.Equals(x.UserId,_session.UserId,StringComparison.OrdinalIgnoreCase)&&string.Equals(x.Role,"admin",StringComparison.OrdinalIgnoreCase))
      :null;
    _cloudIdentity=login.CloudIdentity??await _firebaseClient.AuthenticateLocalUserAsync(
      _session.UserId,localLoginPassword,firebaseOptions.BootstrapKey,bootstrapAdmin);
    _cloudIdentityExpiresAt=DateTimeOffset.UtcNow.AddSeconds(Math.Max(60,_cloudIdentity.ExpiresIn));
    if(string.Equals(_session.Role,"admin",StringComparison.OrdinalIgnoreCase))
      await _firebaseClient.SyncLocalUsersAsync(_cloudIdentity.IdToken,localCredentials);
    _cloudAuthError=null;
   }
   catch(Exception cloudEx){_cloudAuthError=cloudEx.Message;}
   finally{localLoginPassword=string.Empty;}
   if(_cloudAuthError is not null)
   {
    MessageBox.Show("An internet connection and central cloud authentication are required for the Google Drive version.\n\n"+_cloudAuthError,
     "Internet connection required",MessageBoxButton.OK,MessageBoxImage.Warning);
    Close();return;
   }

   _masterManager=new MasterManagerService(_database);
   _milkManager=new MilkManagerService(_database);
   _validator=new ImportValidator(new ReferenceCodeRepository(_database));
   _importEngine=new ImportEngineService(_database);
   _workspace=new RefillWorkspaceService(_database);
   _branchCloud=new BranchCloudSnapshotService(_database);
   _legacyMigration=new LegacyFollowUpMigrationService(_database);
   if(!string.IsNullOrWhiteSpace(_session.Branch))
   {
    var driveBackup=new GoogleDriveBackupService(_database,_branchCloud);
    var driveState=await driveBackup.GetStateAsync(_session.Branch);
    if(driveState is null||await driveBackup.IsBackupDueAsync(_session.Branch)||!File.Exists(GoogleDriveBackupService.OAuthClientPath))
    {
     var driveSetup=new BranchDriveSetupWindow(_database,_branchCloud,_session.Branch){Owner=this};
     if(driveSetup.ShowDialog()!=true)
     {
      MessageBox.Show("A verified Google Drive backup is required before this branch can use the application.","Required backup",MessageBoxButton.OK,MessageBoxImage.Warning);
      Close();return;
     }
    }
    else
    {
     // Even when the 24-hour backup is not due, verify the registered Drive identity online.
     await driveBackup.VerifyAndRegisterBranchAccountAsync(_session.Branch,driveState.Email);
    }

    // Re-check every 10 minutes so an application left open cannot bypass the 24-hour backup rule.
    _driveBackupTimer=new System.Windows.Threading.DispatcherTimer
    {
     Interval=TimeSpan.FromMinutes(10)
    };
    _driveBackupTimer.Tick+=async (_,_) =>
    {
     _driveBackupTimer?.Stop();
     try
     {
      if(await driveBackup.IsBackupDueAsync(_session.Branch))
      {
       var completed=await driveBackup.BackupNowAsync(_session.Branch);
       StatusText.Text=$"Required Google Drive backup completed at {completed.LastSuccessfulBackupUtc}.";
      }
     }
     catch(Exception backupEx)
     {
      MessageBox.Show("The required 24-hour Google Drive backup could not be completed. The application will close until a verified backup can be created.\\n\\n"+backupEx.Message,
       "Required backup failed",MessageBoxButton.OK,MessageBoxImage.Error);
      Close();
     }
     finally
     {
      if(IsLoaded&&IsVisible)_driveBackupTimer?.Start();
     }
    };
    _driveBackupTimer.Start();
   }
   var master=await _masterManager.GetCurrentAsync();
   _milkCount=await _milkManager.GetCountAsync();
   MasterSummaryText.Text=master.Count==0?"No Master stored. Initial setup required.":$"Stored Master: {master.Count:N0} codes.";
   MilkSummaryText.Text=_milkCount==0?"Milk list not loaded.":$"Stored Milk codes: {_milkCount:N0}.";

   SignedInText.Text=$"Signed in: {_session.UserId} ({_session.Role})";
   if(_session.Role=="admin")
   {
    DatabaseSafetyPanel.Visibility=Visibility.Visible;
    AdminReferenceAccessHint.Visibility=Visibility.Visible;
    MasterManagerPanel.Visibility=Visibility.Visible;
    MilkManagerPanel.Visibility=Visibility.Visible;
    var branches=await _workspace.GetBranchesAsync();
    AdminBranchCloudPanel.Visibility=Visibility.Visible;
    AdminCloudBranchComboBox.ItemsSource=branches;
    AdminCloudBranchComboBox.SelectedIndex=branches.Count>0?0:-1;
    AdminUploadCloudButton.IsEnabled=branches.Count>0;
    _settingBranchScope=true;
    BranchScopeComboBox.ItemsSource=new[]{"All Branches"}.Concat(branches).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    BranchScopeComboBox.SelectedIndex=0;BranchScopeComboBox.IsEnabled=true;
    _settingBranchScope=false;
    ManageUsersButton.Visibility=Visibility.Visible;
    ManageCentralBranchesButton.Visibility=Visibility.Visible;
   }
   else
   {
    AdminReferenceAccessHint.Visibility=Visibility.Collapsed;
    _settingBranchScope=true;
    BranchScopeComboBox.ItemsSource=new[]{_session.Branch};
    BranchScopeComboBox.SelectedIndex=0;BranchScopeComboBox.IsEnabled=false;
    _settingBranchScope=false;
    MasterManagerPanel.Visibility=Visibility.Collapsed;
    MilkManagerPanel.Visibility=Visibility.Collapsed;
    LegacyMigrationPanel.Visibility=Visibility.Collapsed;
    DatabaseSafetyPanel.Visibility=Visibility.Visible;
    BranchCloudSnapshotPanel.Visibility=Visibility.Visible;
   }
   await RefreshSalesRangeAsync();
   await LoadCalendarAsync();
   StatusText.Text=_cloudAuthError is null
    ?"Database ready. Local sign-in is connected to the central cloud identity."
    :$"Local database ready. Cloud authentication is unavailable: {_cloudAuthError}";
  }
  catch(Exception ex){StatusText.Text=$"Database initialization failed: {ex.Message}";}
 }

 private async void BranchScope_SelectionChanged(object sender,System.Windows.Controls.SelectionChangedEventArgs e)
 {
  if(_settingBranchScope||_workspace is null||string.IsNullOrWhiteSpace(MonthTextBox.Text))return;
  try{await LoadCalendarAsync();await RefreshSalesRangeAsync();}catch(Exception ex){StatusText.Text=$"Branch scope refresh failed: {ex.Message}";}
 }
 private async void ManageUsers_Click(object sender,RoutedEventArgs e)
 {
  if(_session?.Role!="admin"||_authService is null||_workspace is null)return;
  var previous=BranchScopeComboBox.SelectedItem as string??"All Branches";
  var window=new UserManagementWindow(_authService,_database,_workspace){Owner=this};window.ShowDialog();
  if(_firebaseClient is not null&&_cloudIdentity is not null)
  {
   try
   {
    var cloud=await GetCloudConnectionAsync();
    await cloud.Firebase.SyncLocalUsersAsync(cloud.Identity.IdToken,await _authService.GetCloudCredentialsAsync());
    _cloudAuthError=null;
   }
   catch(Exception ex){_cloudAuthError=ex.Message;StatusText.Text=$"User changes were saved locally, but cloud account synchronization failed: {ex.Message}";}
  }
  var branches=await _workspace.GetBranchesAsync();
  _settingBranchScope=true;
  BranchScopeComboBox.ItemsSource=new[]{"All Branches"}.Concat(branches).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
  BranchScopeComboBox.SelectedItem=BranchScopeComboBox.Items.Contains(previous)?previous:"All Branches";
  _settingBranchScope=false;
  await LoadCalendarAsync();
 }
 private void ManageCentralBranches_Click(object sender,RoutedEventArgs e)
 {
  if(_session?.Role!="admin")return;
  var window=new CentralBranchRegistryWindow{Owner=this};
  window.ShowDialog();
 }

 private async Task<(FirebaseRestClient Firebase,FirebaseIdentity Identity)> GetCloudConnectionAsync()
 {
  if(_session is null)throw new InvalidOperationException("You are not signed in.");
  if((_session.Role=="user"||_session.Role=="branch")&&string.IsNullOrWhiteSpace(_session.Branch))
   throw new InvalidOperationException("The signed-in account has no branch.");
  if(_firebaseClient is null)_firebaseClient=new FirebaseRestClient(FirebaseDesktopOptions.Load());
  if(_cloudIdentity is null)
   throw new InvalidOperationException("Automatic cloud authentication did not complete after local sign-in. "+(_cloudAuthError??"Sign out and sign in again."));
  if(DateTimeOffset.UtcNow>=_cloudIdentityExpiresAt.AddMinutes(-2))
  {
   _cloudIdentity=await _firebaseClient.RefreshIdentityAsync(_cloudIdentity);
   _cloudIdentityExpiresAt=DateTimeOffset.UtcNow.AddSeconds(Math.Max(60,_cloudIdentity.ExpiresIn));
  }
  return (_firebaseClient,_cloudIdentity);
 }

 private async void SearchBranchCloudSnapshot_Click(object sender,RoutedEventArgs e)
 {
  if(_session is null||_database is null||_branchCloud is null)return;
  try
  {
   if(_session.Role!="user"&&_session.Role!="branch"){BranchCloudSnapshotStatusText.Text="Select a branch account to use branch cloud snapshots.";return;}
   BranchCloudSnapshotStatusText.Text="Checking the latest cloud snapshot...";
   var connection=await GetCloudConnectionAsync();
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,_session.Branch,connection.Identity.IdToken);
   if(_remoteBranchSnapshot is null)
   {
    DownloadBranchCloudButton.IsEnabled=false;
    BranchCloudSnapshotStatusText.Text="No cloud snapshot exists for this branch. You can load local sales files and then choose Sync local database to cloud.";
    return;
   }
   DownloadBranchCloudButton.IsEnabled=true;
   BranchCloudSnapshotStatusText.Text=$"Cloud snapshot found: version {_remoteBranchSnapshot.Version}, {_remoteBranchSnapshot.SizeBytes/1024d:N1} KB, updated {_remoteBranchSnapshot.UpdatedAt} by {_remoteBranchSnapshot.UpdatedBy}.";
   var state=await _branchCloud.GetStateAsync(_session.Branch);
   if(state is null)
   {
    var localRange=await _workspace!.GetSalesDataRangeAsync(_session.Branch);
    if(localRange.LineCount==0&&MessageBox.Show(
       "A cloud snapshot exists for this branch and this device has no local sales data. Download the cloud copy now?",
       "Cloud snapshot found",MessageBoxButton.YesNo,MessageBoxImage.Information)==MessageBoxResult.Yes)
      await DownloadBranchCloudSnapshotCoreAsync(connection.Firebase,connection.Identity);
   }
  }
  catch(OperationCanceledException){BranchCloudSnapshotStatusText.Text="Cloud sign-in cancelled. Local data was not changed.";}
  catch(Exception ex){BranchCloudSnapshotStatusText.Text=$"Cloud snapshot search failed: {ex.Message}";}
 }

 private async void DownloadBranchCloudSnapshot_Click(object sender,RoutedEventArgs e)
 {
  if(_session is null||_branchCloud is null)return;
  try
  {
   var connection=await GetCloudConnectionAsync();
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,_session.Branch,connection.Identity.IdToken);
   if(_remoteBranchSnapshot is null){DownloadBranchCloudButton.IsEnabled=false;BranchCloudSnapshotStatusText.Text="No cloud snapshot exists.";return;}
   var answer=MessageBox.Show(
    "Download the cloud copy for this branch? Existing local branch sales, Follow Up, status overrides and saved prescription snapshots will be replaced by the cloud copy. A safety backup is created first.",
    "Download cloud copy",MessageBoxButton.YesNo,MessageBoxImage.Warning);
   if(answer!=MessageBoxResult.Yes)return;
   await DownloadBranchCloudSnapshotCoreAsync(connection.Firebase,connection.Identity);
  }
  catch(OperationCanceledException){BranchCloudSnapshotStatusText.Text="Cloud sign-in cancelled. Local data was not changed.";}
  catch(Exception ex){BranchCloudSnapshotStatusText.Text=$"Cloud download failed: {ex.Message}";}
 }

 private async Task DownloadBranchCloudSnapshotCoreAsync(FirebaseRestClient firebase,FirebaseIdentity identity)
 {
  if(_session is null||_branchCloud is null||_remoteBranchSnapshot is null)return;
  BranchCloudSnapshotStatusText.Text="Downloading and validating the cloud snapshot...";
  await _branchCloud.DownloadRemoteAsync(firebase,_remoteBranchSnapshot,identity.IdToken);
  _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(firebase,_session.Branch,identity.IdToken);
  await RefreshSalesRangeAsync();
  await LoadCalendarAsync();
  BranchCloudSnapshotStatusText.Text=$"Cloud snapshot downloaded successfully. Version {_remoteBranchSnapshot?.Version}. Local branch data is now aligned with the cloud copy.";
  DownloadBranchCloudButton.IsEnabled=true;
 }

 private async void SyncBranchCloudSnapshot_Click(object sender,RoutedEventArgs e)
 {
  if(_session is null||_workspace is null||_branchCloud is null)return;
  try
  {
   if(_session.Role!="user"&&_session.Role!="branch"){BranchCloudSnapshotStatusText.Text="Branch cloud synchronization requires a branch account.";return;}
   var connection=await GetCloudConnectionAsync();
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,_session.Branch,connection.Identity.IdToken);
   var local=await _branchCloud.CreateSnapshotPackageAsync(_session.Branch);
   var state=await _branchCloud.GetStateAsync(_session.Branch);

   if(_remoteBranchSnapshot is null)
   {
    var uploaded=await _branchCloud.UploadCurrentAsync(connection.Firebase,_session.Branch,connection.Identity.IdToken,CurrentUser);
    _remoteBranchSnapshot=uploaded;
    BranchCloudSnapshotStatusText.Text=$"Local branch database uploaded as cloud version {uploaded.Version}.";
    DownloadBranchCloudButton.IsEnabled=true;
    return;
   }

   if(state is not null&&string.Equals(state.BaseCloudVersion,_remoteBranchSnapshot.Version,StringComparison.Ordinal)&&
      string.Equals(state.LastLocalHash,local.Sha256,StringComparison.OrdinalIgnoreCase))
   {
    BranchCloudSnapshotStatusText.Text="The local database is already synchronized with the current cloud snapshot.";
    return;
   }

   if(state is not null&&string.Equals(state.BaseCloudVersion,_remoteBranchSnapshot.Version,StringComparison.Ordinal))
   {
    var uploaded=await _branchCloud.UploadCurrentAsync(connection.Firebase,_session.Branch,connection.Identity.IdToken,CurrentUser);
    _remoteBranchSnapshot=uploaded;
    BranchCloudSnapshotStatusText.Text=$"Local changes uploaded successfully as cloud version {uploaded.Version}.";
    DownloadBranchCloudButton.IsEnabled=true;
    return;
   }

   if(state is not null&&string.Equals(state.LastLocalHash,local.Sha256,StringComparison.OrdinalIgnoreCase))
   {
    await DownloadBranchCloudSnapshotCoreAsync(connection.Firebase,connection.Identity);
    return;
   }

   var baseVersion=state?.BaseCloudVersion??"(none)";
   var dialog=new BranchCloudConflictDialog(_session.Branch,_remoteBranchSnapshot.Version,baseVersion){Owner=this};
   dialog.ShowDialog();
   if(dialog.Choice==BranchCloudConflictChoice.ReplaceCloud)
   {
    var uploaded=await _branchCloud.UploadCurrentAsync(connection.Firebase,_session.Branch,connection.Identity.IdToken,CurrentUser);
    _remoteBranchSnapshot=uploaded;
    BranchCloudSnapshotStatusText.Text=$"Conflict resolved by replacing the cloud copy with this device. New cloud version: {uploaded.Version}.";
    DownloadBranchCloudButton.IsEnabled=true;
   }
   else if(dialog.Choice==BranchCloudConflictChoice.DownloadCloud)
   {
    await DownloadBranchCloudSnapshotCoreAsync(connection.Firebase,connection.Identity);
    BranchCloudSnapshotStatusText.Text+=" Local synchronization was cancelled after downloading the cloud version.";
   }
   else
   {
    BranchCloudSnapshotStatusText.Text="Synchronization cancelled. The local database was not changed.";
   }
  }
  catch(OperationCanceledException){BranchCloudSnapshotStatusText.Text="Cloud sign-in cancelled. Local data was not changed.";}
  catch(Exception ex){BranchCloudSnapshotStatusText.Text=$"Cloud synchronization failed: {ex.Message}";}
 }

 private string? SelectedAdminCloudBranch=>AdminCloudBranchComboBox.SelectedItem as string;

 private async void SearchAdminBranchCloud_Click(object sender,RoutedEventArgs e)
 {
  if(_session?.Role!="admin"||_branchCloud is null)return;
  var branch=SelectedAdminCloudBranch;
  if(string.IsNullOrWhiteSpace(branch)){AdminBranchCloudStatusText.Text="Select a branch first.";return;}
  try
  {
   AdminBranchCloudStatusText.Text=$"Searching cloud storage for branch {branch}...";
   AdminDownloadCloudButton.IsEnabled=false;
   var connection=await GetCloudConnectionAsync();
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,branch,connection.Identity.IdToken);
   if(_remoteBranchSnapshot is null)
   {
    AdminBranchCloudStatusText.Text=$"No cloud file exists for branch {branch}. You can upload this branch's local data.";
    return;
   }
   AdminDownloadCloudButton.IsEnabled=true;
   AdminBranchCloudStatusText.Text=$"Cloud file exists for {branch}. Version {_remoteBranchSnapshot.Version}; {_remoteBranchSnapshot.SizeBytes/1024d:N1} KB; updated {_remoteBranchSnapshot.UpdatedAt} by {_remoteBranchSnapshot.UpdatedBy}.";
  }
  catch(Exception ex){AdminBranchCloudStatusText.Text=$"Cloud file search failed: {ex.Message}";}
 }

 private async void UploadAdminBranchCloud_Click(object sender,RoutedEventArgs e)
 {
  if(_session?.Role!="admin"||_branchCloud is null)return;
  var branch=SelectedAdminCloudBranch;
  if(string.IsNullOrWhiteSpace(branch)){AdminBranchCloudStatusText.Text="Select a branch first.";return;}
  try
  {
   var connection=await GetCloudConnectionAsync();
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,branch,connection.Identity.IdToken);
   var warning=_remoteBranchSnapshot is null
    ?$"No cloud file exists for {branch}. Upload the local data for this branch as the first cloud snapshot?"
    :$"A cloud file already exists for {branch} (version {_remoteBranchSnapshot.Version}). Replace it with this device's current local data for that branch?";
   if(MessageBox.Show(warning,"Upload branch cloud file",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
   AdminBranchCloudStatusText.Text=$"Preparing and uploading branch {branch}...";
   var uploaded=await _branchCloud.UploadCurrentAsync(connection.Firebase,branch,connection.Identity.IdToken,CurrentUser);
   _remoteBranchSnapshot=uploaded;
   AdminDownloadCloudButton.IsEnabled=true;
   AdminBranchCloudStatusText.Text=$"Upload completed. Branch {branch}, cloud version {uploaded.Version}, {uploaded.SizeBytes/1024d:N1} KB.";
  }
  catch(Exception ex){AdminBranchCloudStatusText.Text=$"Cloud upload failed: {ex.Message}";}
 }

 private async void DownloadAdminBranchCloud_Click(object sender,RoutedEventArgs e)
 {
  if(_session?.Role!="admin"||_branchCloud is null)return;
  var branch=SelectedAdminCloudBranch;
  if(string.IsNullOrWhiteSpace(branch)){AdminBranchCloudStatusText.Text="Select a branch first.";return;}
  try
  {
   var connection=await GetCloudConnectionAsync();
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,branch,connection.Identity.IdToken);
   if(_remoteBranchSnapshot is null)
   {
    AdminDownloadCloudButton.IsEnabled=false;
    AdminBranchCloudStatusText.Text=$"No cloud file exists for branch {branch}.";
    return;
   }
   if(MessageBox.Show(
      $"Download cloud version {_remoteBranchSnapshot.Version} for branch {branch}? Only this branch's sales, Follow Up, status overrides and saved prescriptions will be replaced. Other branches, local accounts, Master/Milk references and settings remain unchanged. A safety backup is created first.",
      "Download branch cloud file",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
   AdminBranchCloudStatusText.Text=$"Downloading and validating cloud file for {branch}...";
   await _branchCloud.DownloadRemoteAsync(connection.Firebase,_remoteBranchSnapshot,connection.Identity.IdToken);
   _remoteBranchSnapshot=await _branchCloud.GetRemoteSnapshotAsync(connection.Firebase,branch,connection.Identity.IdToken);
   await RefreshSalesRangeAsync();
   await LoadCalendarAsync();
   AdminBranchCloudStatusText.Text=$"Cloud file downloaded successfully for {branch}. Version {_remoteBranchSnapshot?.Version}.";
  }
  catch(Exception ex){AdminBranchCloudStatusText.Text=$"Cloud download failed: {ex.Message}";}
 }

 private async void CloudReferenceSync_Click(object sender,RoutedEventArgs e)
 {
  if(_session is null||_database is null||_masterManager is null||_milkManager is null)return;
  var syncStage="Preparing Google Drive central reference service";
  try
  {
   var sync=new GoogleDriveCentralReferenceSyncService();
   if(string.Equals(_session.Role,"admin",StringComparison.OrdinalIgnoreCase))
   {
    AdminReferenceAccessHint.Visibility=Visibility.Collapsed;
    MasterManagerPanel.Visibility=Visibility.Visible;
    MilkManagerPanel.Visibility=Visibility.Visible;
    syncStage="Reading local Master and Milk references";
    var master=await _masterManager.GetCurrentAsync();
    var milk=await _milkManager.GetCurrentAsync();
    if(master.Count==0||milk.Count==0)
    {
     var missing=string.Join(" and ",new[]{master.Count==0?"Master":"",milk.Count==0?"Milk":""}.Where(x=>x.Length>0));
     StatusText.Text=$"Central Admin verified. {missing} reference is not loaded yet. Use the {missing} upload tool(s), then select Central Reference Sync again to publish.";
     return;
    }
    if(MessageBox.Show($"Publish the current Master ({master.Count:N0} codes) and Milk ({milk.Count:N0} codes) to the Admin Google Drive central folder? Branch accounts with Viewer access will receive this version on their next sync.","Publish central reference",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
    StatusText.Text="Publishing versioned Master and Milk reference data to Google Drive...";
    syncStage="Uploading and verifying the immutable Google Drive release";
    var version=await sync.PublishAsync(master,milk,_session.UserId);
    CentralReferenceVersionText.Text=version;
    await GoogleDriveCentralReferenceSyncService.SaveLocalVersionAsync(_database,version,DateTimeOffset.UtcNow.ToString("O"));
    StatusText.Text=$"Central reference published successfully to Google Drive. Version: {version}.";
    MessageBox.Show($"Published central reference version:\n{version}","Central publish complete",MessageBoxButton.OK,MessageBoxImage.Information);
   }
   else
   {
    if(_branchCloud is null||string.IsNullOrWhiteSpace(_session.Branch))
     throw new InvalidOperationException("The signed-in branch has no registered Google Drive account.");
    var backupService=new GoogleDriveBackupService(_database,_branchCloud);
    var branchDrive=await backupService.GetStateAsync(_session.Branch);
    if(branchDrive is null)
     throw new InvalidOperationException("Register this branch's Google Drive account before downloading central references.");
    StatusText.Text="Checking for the latest Admin-published Google Drive reference release...";
    syncStage="Locating the Admin-owned central folder and verifying Viewer access";
    var snapshot=await sync.DownloadCurrentAsync(branchDrive.Email);
    if(snapshot is null)throw new InvalidOperationException("No central reference has been published yet, or the Admin central folder has not been shared with this branch as Viewer.");
    if(string.Equals(snapshot.Version,CentralReferenceVersionText.Text,StringComparison.Ordinal))return;
    if(MessageBox.Show($"Apply central reference version {snapshot.Version}?\nMaster: {snapshot.Master.Count:N0} codes\nMilk: {snapshot.Milk.Count:N0} codes\n\nBoth local reference tables will be replaced together. Sales history and Follow Up will remain untouched.","Download central reference",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
    syncStage="Applying hash-verified references to local SQLite";
    await sync.ApplyToLocalAsync(_database,snapshot);
    _milkCount=snapshot.Milk.Count;
    MasterSummaryText.Text=$"Central Master: {snapshot.Master.Count:N0} codes.";
    MilkSummaryText.Text=$"Central Milk: {_milkCount:N0} codes.";
    CentralReferenceVersionText.Text=snapshot.Version;
    StatusText.Text=$"Central reference {snapshot.Version} applied from Google Drive. Sales and Follow Up were preserved.";
    await LoadCalendarAsync();
   }
  }
  catch(Exception ex)
  {
   StatusText.Text=$"Central reference sync failed during: {syncStage}. {ex.Message}";
   MessageBox.Show($"Central reference synchronization could not be completed.\n\nStage: {syncStage}\n\n{ex.Message}\n\nThe downloaded release is verified before any local changes are committed.","Central reference sync",MessageBoxButton.OK,MessageBoxImage.Warning);
  }
 }

 private void SignOut_Click(object sender,RoutedEventArgs e)=>Close();

 private async void LoadDashboard_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null)return;
  try
  {
   var month=DashboardMonthTextBox.Text.Trim();
   var current=await _workspace.GetMonthlyAnalyticsAsync(month,CurrentBranchScope);
   var date=DateOnly.ParseExact(month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture);
   var previous=await _workspace.GetMonthlyAnalyticsAsync(date.AddMonths(-1).ToString("yyyy-MM",CultureInfo.InvariantCulture),CurrentBranchScope);
   decimal Rate(int value,int total)=>total==0?0:Math.Round((decimal)value*100/total,1);
   decimal ValueRate(decimal value,decimal total)=>total==0?0:Math.Round(value*100/total,1);
   var completeRate=Rate(current.Complete,current.Total);
   var approvedRate=Rate(current.Approved,current.Total);
   var valueRate=ValueRate(current.ApprovedValue,current.TotalValue);
   DashTotalText.Text=current.Total.ToString("N0",CultureInfo.CurrentCulture);
   DashCompleteText.Text=current.Complete.ToString("N0",CultureInfo.CurrentCulture);
   DashIncompleteText.Text=current.Incomplete.ToString("N0",CultureInfo.CurrentCulture);
   DashRateText.Text=completeRate.ToString("N1",CultureInfo.CurrentCulture)+"%";
   DashApprovedText.Text=current.Approved.ToString("N0",CultureInfo.CurrentCulture);
   DashTotalValueText.Text=current.TotalValue.ToString("N2",CultureInfo.CurrentCulture);
   DashApprovedValueText.Text=current.ApprovedValue.ToString("N2",CultureInfo.CurrentCulture);
   DashCompleteProgress.Value=(double)completeRate;
   DashApprovedProgress.Value=(double)approvedRate;
   DashValueProgress.Value=(double)valueRate;
   var prevRate=Rate(previous.Complete,previous.Total);
   DashCompareText.Text=$"{current.Month} vs {previous.Month}: Customers {current.Total-previous.Total:+#;-#;0} ({previous.Total:N0} → {current.Total:N0}); Completion rate {(completeRate-prevRate):+#0.0;-#0.0;0.0} percentage points ({prevRate:N1}% → {completeRate:N1}%); Approved refills {current.Approved-previous.Approved:+#;-#;0}; Approved Pre-Net Value {(current.ApprovedValue-previous.ApprovedValue):+#,##0.00;-#,##0.00;0.00}.";
   var a=current.Actions;
   DashActionsText.Text=$"Ineligible: {a.GetValueOrDefault(1)}  •  Not contacted: {a.GetValueOrDefault(2)}  •  No answer: {a.GetValueOrDefault(3)}  •  Approved: {a.GetValueOrDefault(4)}  •  Rejected: {a.GetValueOrDefault(5)}";
   StatusText.Text=$"Monthly dashboard loaded for {month}; comparison uses the previous calendar month.";
  }
  catch(Exception ex){StatusText.Text=$"Dashboard load failed: {ex.Message}";}
 }

 private async Task RefreshSalesRangeAsync()
 {
  if(_workspace is null)return;
  var range=await _workspace.GetSalesDataRangeAsync(CurrentBranchScope);
  DataRangeText.Text=range.LineCount==0?"No sales lines are stored in this scope.":
   $"Stored period: {range.FromDate} → {range.ToDate}  •  {range.LineCount:N0} purchase lines  •  {range.InvoiceCount:N0} invoices";
  if(DateOnly.TryParseExact(range.FromDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var from))
   DataFromDatePicker.SelectedDate=from.ToDateTime(TimeOnly.MinValue);
  if(DateOnly.TryParseExact(range.ToDate,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var to))
   DataToDatePicker.SelectedDate=to.ToDateTime(TimeOnly.MinValue);
 }

 private async void DeletePeriod_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||_session is null)
  {StatusText.Text="Sign in before deleting a stored sales period.";return;}
  try
  {
   if(DataFromDatePicker.SelectedDate is null||DataToDatePicker.SelectedDate is null)
    throw new InvalidOperationException("Choose both From and To dates.");
   var from=DataFromDatePicker.SelectedDate.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   var to=DataToDatePicker.SelectedDate.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   if(MessageBox.Show($"Delete all sales lines from {from} through {to} in the selected data scope?\n\nFollow Up notes/actions and saved prescription snapshots will be preserved. This cannot be undone without a database backup.",
    "Confirm sales period deletion",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
   var deleted=await _workspace.DeletePeriodAsync(from,to,CurrentBranchScope);
   await RefreshSalesRangeAsync();await LoadCalendarAsync();
   StatusText.Text=$"Deleted {deleted:N0} sales lines. Follow Up and saved prescription records were preserved.";
  }
  catch(Exception ex){StatusText.Text=$"Delete period failed: {ex.Message}";}
 }

 private async Task LoadCalendarAsync()
 {
  if(_workspace is null)return;
  var month=MonthTextBox.Text.Trim();
  var items=await _workspace.GetCalendarAsync(month,CurrentBranchScope);
  var first=DateOnly.ParseExact(month+"-01","yyyy-MM-dd",CultureInfo.InvariantCulture);
  var todayText=DateTime.Today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
  if(!DateOnly.TryParseExact(SelectedDueDateText.Text,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var selectedDate)||SelectedDueDateText.Text[..7]!=month)
  {
   SelectedDueDateText.Text=month==DateTime.Today.ToString("yyyy-MM",CultureInfo.InvariantCulture)?todayText:"none";
  }
  if(ExploreFromDatePicker.SelectedDate is null||ExploreToDatePicker.SelectedDate is null)
  {
   ExploreFromDatePicker.SelectedDate=first.ToDateTime(TimeOnly.MinValue);
   ExploreToDatePicker.SelectedDate=first.AddDays(DateTime.DaysInMonth(first.Year,first.Month)-1).ToDateTime(TimeOnly.MinValue);
  }
  ExplorePeriodText.Text=$"Explore period: {ExploreFromDatePicker.SelectedDate:yyyy-MM-dd} → {ExploreToDatePicker.SelectedDate:yyyy-MM-dd}";
  DetailsExplorePeriodText.Text=$"Period: {ExploreFromDatePicker.SelectedDate:yyyy-MM-dd} → {ExploreToDatePicker.SelectedDate:yyyy-MM-dd}";
  CalendarMonthTitleText.Text=first.ToDateTime(TimeOnly.MinValue).ToString("MMMM yyyy",CultureInfo.CurrentCulture);
  CalendarDaysPanel.Children.Clear();
  for(var i=0;i<(int)first.DayOfWeek;i++)CalendarDaysPanel.Children.Add(new System.Windows.Controls.Border{Margin=new Thickness(3)});
  var byDate=items.ToDictionary(x=>x.DueDate,StringComparer.Ordinal);
  for(var day=1;day<=DateTime.DaysInMonth(first.Year,first.Month);day++)
  {
   var date=new DateOnly(first.Year,first.Month,day).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   byDate.TryGetValue(date,out var item);
   var isToday=date==DateTime.Today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   // Keep the selected date highlighted after every calendar reload;
   // non-selected dates retain their data-state colors.
   var isSelected=date==SelectedDueDateText.Text;
   var fill=isSelected?System.Windows.Media.Color.FromRgb(191,219,254):
    item is null?System.Windows.Media.Color.FromRgb(239,246,255):
    item.IncompleteCustomers>0?System.Windows.Media.Color.FromRgb(255,213,79):System.Windows.Media.Color.FromRgb(134,239,172);
   var button=new System.Windows.Controls.Button{Tag=date,Height=40,Margin=new Thickness(2),Padding=new Thickness(2),
    Background=new System.Windows.Media.SolidColorBrush(fill),Foreground=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20,36,58)),
    BorderBrush=new System.Windows.Media.SolidColorBrush(date==SelectedDueDateText.Text?System.Windows.Media.Color.FromRgb(29,78,216):isToday?System.Windows.Media.Color.FromRgb(100,116,139):System.Windows.Media.Color.FromRgb(203,213,225)),BorderThickness=new Thickness(date==SelectedDueDateText.Text?3:isToday?2:1),
    HorizontalContentAlignment=System.Windows.HorizontalAlignment.Stretch,VerticalContentAlignment=System.Windows.VerticalAlignment.Stretch};
   var content=new System.Windows.Controls.StackPanel{VerticalAlignment=System.Windows.VerticalAlignment.Center};
   content.Children.Add(new System.Windows.Controls.TextBlock{Text=day.ToString(CultureInfo.InvariantCulture),FontSize=15,FontWeight=FontWeights.Bold,Foreground=System.Windows.Media.Brushes.Black});
   content.Children.Add(new System.Windows.Controls.TextBlock{Text=(item?.CustomerCount??0).ToString("N0",CultureInfo.InvariantCulture),FontSize=12,FontWeight=FontWeights.Bold,Foreground=System.Windows.Media.Brushes.Black});
   button.Content=content;
   button.Click+=(sender,args)=>
   {
    SelectedDueDateText.Text=date;
    ExploreFromDatePicker.SelectedDate=DateOnly.ParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue);
    ExploreToDatePicker.SelectedDate=ExploreFromDatePicker.SelectedDate;
    ExplorePeriodText.Text=$"Explore period: {date} → {date}";
    DetailsExplorePeriodText.Text=$"Period: {date} → {date}";
    foreach(var child in CalendarDaysPanel.Children.OfType<System.Windows.Controls.Button>())
    {
     var childDate=child.Tag as string;var childToday=childDate==todayText;var childSelected=childDate==date;
     byDate.TryGetValue(childDate??string.Empty,out var childItem);
     var childFill=childSelected?System.Windows.Media.Color.FromRgb(191,219,254):
      childItem is null?System.Windows.Media.Color.FromRgb(239,246,255):
      childItem.IncompleteCustomers>0?System.Windows.Media.Color.FromRgb(255,213,79):System.Windows.Media.Color.FromRgb(134,239,172);
     child.Background=new System.Windows.Media.SolidColorBrush(childFill);
     child.BorderThickness=new Thickness(childSelected?3:childToday?2:1);
     child.BorderBrush=new System.Windows.Media.SolidColorBrush(childSelected?System.Windows.Media.Color.FromRgb(37,99,235):childToday?System.Windows.Media.Color.FromRgb(100,116,139):System.Windows.Media.Color.FromRgb(203,213,225));
    }
   };
   CalendarDaysPanel.Children.Add(button);
  }
  StatusText.Text=$"Calendar loaded for {month}.";
 }

 private (string FromDate,string ToDate) GetSelectedExplorePeriod()
 {
  if(ExploreFromDatePicker.SelectedDate is not DateTime from||ExploreToDatePicker.SelectedDate is not DateTime to)
   throw new InvalidOperationException("Choose both the start and end dates for the Explore period.");
  var fromDate=from.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
  var toDate=to.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
  if(string.CompareOrdinal(fromDate,toDate)>0)
   throw new InvalidOperationException("The Explore period start date must be on or before its end date.");
  return(fromDate,toDate);
 }

 private async void ExploreSelectedDay_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null)return;
  try
  {
   var (fromDate,toDate)=GetSelectedExplorePeriod();
   await LoadDueExploreSnapshotAsync(fromDate,toDate);
   _isMemberSearchView=false;
   var periodLines=_exploreSnapshot.Rows.Where(row=>string.CompareOrdinal(row.EffectiveDueDate,fromDate)>=0&&string.CompareOrdinal(row.EffectiveDueDate,toDate)<=0).ToList();
   BindExploreRows(periodLines);
   ExplorePeriodText.Text=$"Explore period: {fromDate} → {toDate}";
   DetailsExplorePeriodText.Text=$"Period: {fromDate} → {toDate}";
   MainTabs.SelectedIndex=2;
   StatusText.Text=$"Loaded all due purchase lines from {fromDate} through {toDate}, including completed records.";
  }
  catch(Exception ex){StatusText.Text=$"Explore failed: {ex.Message}";}
 }

 private async void LoadCalendar_Click(object sender,RoutedEventArgs e)
 {
  try{await LoadCalendarAsync();}catch(Exception ex){StatusText.Text=$"Calendar load failed: {ex.Message}";}
 }

 private async void SelectMaster_Click(object sender,RoutedEventArgs e)
 {
  if(_masterManager is null||_session?.Role!="admin")return;
  var dialog=ExcelDialog("Select Master workbook");if(dialog.ShowDialog()!=true)return;
  try
  {
   StatusText.Text="Reading Master column A and comparing...";
   var incoming=_masterReader.Read(dialog.FileName);var diff=await _masterManager.CompareAsync(incoming);
   _pendingMaster=incoming;_pendingMasterPath=dialog.FileName;MasterPathText.Text=$"Master: {dialog.FileName}";
   MasterSummaryText.Text=$"Added: {diff.AddedCount:N0} | Removed: {diff.RemovedCount:N0} | Unchanged: {diff.UnchangedCount:N0} | New total: {incoming.Count:N0}";
   PreviewGrid.ItemsSource=diff.Added.Select(x=>new{Change="ADDED",x.Code}).Concat(diff.Removed.Select(x=>new{Change="REMOVED",x.Code})).Take(1000).ToList();
   if(diff.AddedCount+diff.RemovedCount==0)PreviewGrid.ItemsSource=new[]{new{Change="NO CHANGES",Code="Master matches stored list."}};
   CommitMasterButton.IsEnabled=true;StatusText.Text="Master comparison ready. No database changes made.";
  }
  catch(Exception ex){_pendingMaster=null;_pendingMasterPath=null;CommitMasterButton.IsEnabled=false;StatusText.Text=$"Master compare failed: {ex.Message}";}
 }

 private async void CommitMaster_Click(object sender,RoutedEventArgs e)
 {
  if(_masterManager is null||_session?.Role!="admin"||_pendingMaster is null||_pendingMasterPath is null)return;
  if(MessageBox.Show("Replace stored Master codes? Historical sales, Follow Up and manual overrides will NOT be deleted.","Confirm Master update",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
  try
  {
   CommitMasterButton.IsEnabled=false;var result=await _masterManager.CommitAsync(_pendingMaster,_pendingMasterPath);
   MasterSummaryText.Text=$"Master updated: {result.TotalCodes:N0} | Added: {result.Added:N0} | Removed: {result.Removed:N0}";
   StatusText.Text="Master saved locally. Historical sales and Follow Up are preserved. Use Central Reference Sync with Central Admin to publish this update.";
   _pendingMaster=null;_pendingMasterPath=null;
  }
  catch(Exception ex){StatusText.Text=$"Master update failed and was rolled back: {ex.Message}";CommitMasterButton.IsEnabled=true;}
 }

 private async void SelectMilk_Click(object sender,RoutedEventArgs e)
 {
  if(_milkManager is null||_session?.Role!="admin")return;
  var dialog=ExcelDialog("Select Milk codes workbook");if(dialog.ShowDialog()!=true)return;
  try
  {
   var incoming=_masterReader.Read(dialog.FileName);
   if(incoming.Count==0)throw new InvalidOperationException("The Milk workbook contains no usable item codes.");
   var existing=await _milkManager.GetCurrentAsync();
   var preserve=PreserveMilkCodesCheckBox.IsChecked==true;
   var mode=preserve?"merge with the saved Milk list":"replace the saved Milk list";
   var existingCodes=existing.Select(x=>CodeNormalizer.Normalize(x.Code)).ToHashSet(StringComparer.OrdinalIgnoreCase);
   var newCodes=incoming.Select(x=>CodeNormalizer.Normalize(x.Code)).Where(x=>x.Length>0).Distinct(StringComparer.OrdinalIgnoreCase)
    .Count(x=>!existingCodes.Contains(x));
   if(MessageBox.Show($"Milk codes found: {incoming.Count:N0}\nNew codes not currently saved: {newCodes:N0}\n\nImport this independent Milk reference and {mode}?\nMilk codes are matched directly against sales item codes; they do not need to exist in Master.", "Confirm Milk update",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
   _milkCount=await _milkManager.ReplaceAsync(incoming,dialog.FileName,preserveExisting:preserve);
   MilkPathText.Text=$"Milk: {dialog.FileName}";
   MilkSummaryText.Text=$"Stored Milk codes: {_milkCount:N0} | Codes in file: {incoming.Count:N0}"+(preserve?" (saved list merged).":" (saved list replaced).");
   StatusText.Text=preserve?"Milk reference merged and saved locally. Use Central Reference Sync with Central Admin to publish this update.":"Milk reference replaced and saved locally. Use Central Reference Sync with Central Admin to publish this update.";
  }
  catch(Exception ex){StatusText.Text=$"Milk update failed: {ex.Message}";}
 }

 private async void ImportLegacyFollowUp_Click(object sender,RoutedEventArgs e)
 {
  if(_legacyMigration is null||_session?.Role!="admin")return;
  var dialog=ExcelDialog("Select legacy customer follow up export");if(dialog.ShowDialog()!=true)return;
  try
  {
   var rows=_legacyFollowUpReader.Read(dialog.FileName);
   if(MessageBox.Show($"Import {rows.Count:N0} legacy Follow Up rows?\n\nExisting Notes and Actions will be preserved unless a non-empty legacy value is supplied. Legacy Status becomes Modified Status, never Auto Status. Unmatched rows are archived, not discarded.","Confirm legacy migration",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
   var result=await _legacyMigration.ImportAsync(rows,dialog.FileName);
   StatusText.Text=$"Legacy Follow Up migration: {result.MatchedRows:N0} matched / {result.UnmatchedRows:N0} unmatched | Status overrides: {result.AppliedStatusOverrides:N0} | Due date overrides: {result.AppliedDueDateOverrides:N0}.";
   if(result.UnmatchedRows>0)MessageBox.Show(string.Join("\n",result.UnmatchedReasons.Take(15)),"Rows requiring reconciliation",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  catch(Exception ex){StatusText.Text=$"Legacy Follow Up migration failed and was rolled back: {ex.Message}";}
 }
 private async void ReconcileLegacyFollowUp_Click(object sender,RoutedEventArgs e)
 {
  if(_legacyMigration is null||_session?.Role!="admin")return;
  try
  {
   var result=await _legacyMigration.ReconcileUnmatchedAsync();
   StatusText.Text=$"Reconciliation checked {result.TotalRows:N0} archived rows: {result.MatchedRows:N0} now matched, {result.UnmatchedRows:N0} still unmatched.";
   if(result.UnmatchedRows>0)MessageBox.Show(string.Join("\n",result.UnmatchedReasons.Take(15)),"Unmatched legacy rows",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  catch(Exception ex){StatusText.Text=$"Reconciliation failed: {ex.Message}";}
 }

 private void SelectSalesFiles_Click(object sender,RoutedEventArgs e)
 {
  var dialog=new OpenFileDialog{Filter="Excel Sales Files (*.xlsx;*.xlsm)|*.xlsx;*.xlsm",Multiselect=true,Title="Select one or more sales workbooks"};
  if(dialog.ShowDialog()!=true)return;
  try
  {
   var summaries=new List<string>();var warnings=new List<string>();
   foreach(var file in dialog.FileNames)
   {
    if(_pendingSalesFiles.Contains(file,StringComparer.OrdinalIgnoreCase))continue;
    var result=_excel.ReadWorkbook(file);
    _pendingSalesFiles.Add(file);
    _selectedRows.AddRange(result.Rows);
    summaries.Add($"{Path.GetFileName(file)}: {result.Rows.Count:N0} rows");
    if(result.Warnings.Count>0)warnings.Add($"{Path.GetFileName(file)}: {result.Warnings.Count} warnings");
   }
   Q1PathText.Text="Selected sales files: "+string.Join(" | ",summaries);
   Q2PathText.Text="";
   PreviewGrid.ItemsSource=_selectedRows.Take(250).Select(row=>new{row.SourceFile,row.Branch,row.ReceiptNumber,row.TrxDate,row.TrxTime,row.MembershipId,row.ItemCode,row.Description,row.Quantity,row.PreNetValue}).ToList();
   StatusText.Text=$"Parsed {dialog.FileNames.Length} file(s). Selected total: {_selectedRows.Count:N0} rows. "+string.Join("; ",warnings);
   ImportSelectedButton.IsEnabled=_selectedRows.Count>0;
  }
  catch(Exception ex){StatusText.Text=$"Sales workbook read failed: {ex.Message}";}
 }

 private async void ImportSelected_Click(object sender,RoutedEventArgs e)
 {
  if(_validator is null||_importEngine is null||_selectedRows.Count==0)return;
  try
  {
   if(_milkCount==0)throw new InvalidOperationException("Load the Milk codes workbook before importing. Accurate milk classification is required for refill rules.");
   ImportSelectedButton.IsEnabled=false;
   var validation=await _validator.ValidateAsync(_selectedRows,KeepMilkCheckBox.IsChecked==true,CurrentBranchScope);
   var rejected=validation.RejectedCodes.Sum(x=>x.RowCount);
   var omitted=_selectedRows.Count-validation.AcceptedRows.Count-rejected;
   var message=$"Source rows: {_selectedRows.Count:N0}\nAccepted by Master or Milk match: {validation.AcceptedRows.Count:N0}\nRejected (not in Master or Milk / invalid): {rejected:N0}\nMilk omitted by choice: {omitted:N0}\n\nMilk is matched independently; its codes do not need to exist in Master. Proceed with transactional import?";
   if(MessageBox.Show(message,"Review Q1/Q2 import",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
   var result=await _importEngine.ImportAsync(_selectedRows,KeepMilkCheckBox.IsChecked==true,CurrentBranchScope);
   var archiveMessage="";
   try
   {
    var archiveFolder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive","SalesImports");
    Directory.CreateDirectory(archiveFolder);
    foreach(var source in _pendingSalesFiles.Where(File.Exists))
    {
     var archivedName=$"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}_{Path.GetFileName(source)}";
     File.Copy(source,Path.Combine(archiveFolder,archivedName),false);
    }
    archiveMessage=$" Original workbooks archived locally in {archiveFolder}.";
    _pendingSalesFiles.Clear();
   }
   catch(Exception archiveError){archiveMessage=$" Warning: import succeeded, but source-file archiving failed: {archiveError.Message}";}
   StatusText.Text=$"Import completed. Accepted lines: {result.AcceptedRows:N0} | Inserted: {result.InsertedRows:N0} | Updated: {result.UpdatedRows:N0} | Duplicate rows merged: {result.DuplicateRowsMerged:N0} | Rejected: {result.RejectedRows:N0} | Milk omitted: {result.MilkRowsOmitted:N0}."+archiveMessage;
   PreviewGrid.ItemsSource=result.RejectedCodes.Select(item=>new{Change="REJECTED",item.Code,item.Description,item.RowCount,item.Reason}).ToList();
   _selectedRows.Clear();Q1PathText.Text="No sales files selected.";Q2PathText.Text="";
   await LoadCalendarAsync();await RefreshSalesRangeAsync();
  }
  catch(Exception ex){StatusText.Text=$"Import failed; transaction was rolled back: {ex.Message}";}
  finally{ImportSelectedButton.IsEnabled=_selectedRows.Count>0;}
 }

 private static IReadOnlyList<ConclusionSummary> BuildConclusionRows(IEnumerable<PurchaseLineView> rows)
 {
  var groups=rows.GroupBy(x=>x.InvoiceKey).ToList();
  var colors=BuildUniqueInvoiceColors(groups.Select(g=>g.Key));
  return groups.Select(g=>
  {
   var first=g.First();
   return new ConclusionSummary(g.Key,first.MembershipId,first.LoyaltyPhone,first.LoyaltyName,first.TrxDate,
    first.EffectiveDueDate,first.InvoicePreNetSum,g.All(x=>x.EffectiveStatus=="Complete")?"Complete":"Incomplete",first.Notes??"",first.Action??"",g.Any(x=>!string.IsNullOrWhiteSpace(x.ModifiedDueDate)||!string.IsNullOrWhiteSpace(x.InvoiceModifiedDueDate)),colors[g.Key],first.NphiesPayerCode);
  }).OrderBy(x=>x.LoyaltyName,StringComparer.CurrentCultureIgnoreCase).ToList();
 }

 private bool IsSnapshotForPeriod(string fromDate,string toDate)=>
  string.Equals(_snapshotFromDate,fromDate,StringComparison.Ordinal)&&
  string.Equals(_snapshotToDate,toDate,StringComparison.Ordinal)&&
  string.Equals(_snapshotBranch,CurrentBranchScope,StringComparison.OrdinalIgnoreCase);

 private async Task LoadDueExploreSnapshotAsync(string fromDate,string toDate)
 {
  if(_workspace is null)throw new InvalidOperationException("Workspace is not ready.");
  var rows=await _workspace.GetDueExplorePeriodSnapshotAsync(fromDate,toDate,CurrentBranchScope);
  _exploreSnapshot.Replace(rows);
  _snapshotCompleteInvoices.Clear();
  foreach(var invoiceKey in rows.Select(row=>row.InvoiceKey).Distinct(StringComparer.Ordinal))
   _snapshotCompleteInvoices.Add(invoiceKey);
  _snapshotFromDate=fromDate;
  _snapshotToDate=toDate;
  _snapshotBranch=CurrentBranchScope;
 }

 private void BindExploreRows(IReadOnlyList<PurchaseLineView> rows)
 {
  _exploreSnapshot.Merge(rows);
  var groups=rows.GroupBy(x=>x.InvoiceKey).ToList();
  var invoiceColors=BuildUniqueInvoiceColors(groups.Select(g=>g.Key));
  _visibleExploreRows=rows.Select(row=>row with { HistoryInvoiceColor=invoiceColors[row.InvoiceKey] }).ToList();
  DetailsGrid.ItemsSource=_visibleExploreRows;
  ConclusionGrid.ItemsSource=BuildConclusionRows(rows);
  _allCards=groups.Select(g=>
  {
   var first=g.First();var status=g.All(x=>x.EffectiveStatus=="Complete")?"Complete":"Incomplete";
   return new InvoiceCardSummary(g.Key,first.MembershipId,first.LoyaltyName,first.LoyaltyPhone,first.EffectiveDueDate,status,first.Action??"",first.Notes??"",first.InvoicePreNetSum,!string.IsNullOrWhiteSpace(first.ModifiedDueDate)||!string.IsNullOrWhiteSpace(first.InvoiceModifiedDueDate),invoiceColors[g.Key],first.NphiesPayerCode);
  }).OrderBy(x=>x.LoyaltyName,StringComparer.CurrentCultureIgnoreCase).ToList();
  _cardsPageIndex=Math.Clamp(_cardsPageIndex,0,Math.Max(0,(_allCards.Count-1)/CardsPerPage));
  ShowCardsPage();
 }

 private void ShowCardsPage()
 {
  var pageCount=Math.Max(1,(int)Math.Ceiling(_allCards.Count/(double)CardsPerPage));
  _cardsPageIndex=Math.Clamp(_cardsPageIndex,0,pageCount-1);
  CardsItemsControl.ItemsSource=_allCards.Skip(_cardsPageIndex*CardsPerPage).Take(CardsPerPage).ToList();
  CardsPageText.Text=$"Page {_cardsPageIndex+1} of {pageCount}  •  {_allCards.Count:N0} customers";
  CardsPreviousButton.IsEnabled=_cardsPageIndex>0;
  CardsNextButton.IsEnabled=_cardsPageIndex<pageCount-1;
 }
 private void CardsPrevious_Click(object sender,RoutedEventArgs e){if(_cardsPageIndex>0){_cardsPageIndex--;ShowCardsPage();}}
 private void CardsNext_Click(object sender,RoutedEventArgs e){if((_cardsPageIndex+1)*CardsPerPage<_allCards.Count){_cardsPageIndex++;ShowCardsPage();}}

 private async void OpenDetails_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null)return;
  try
  {
   var (fromDate,toDate)=GetSelectedExplorePeriod();
   if(!IsSnapshotForPeriod(fromDate,toDate))await LoadDueExploreSnapshotAsync(fromDate,toDate);
   _isMemberSearchView=false;
   decimal? min=ParseOptionalDecimal(MinValueTextBox.Text);decimal? max=ParseOptionalDecimal(MaxValueTextBox.Text);
   var rows=_exploreSnapshot.Rows.Where(row=>string.CompareOrdinal(row.EffectiveDueDate,fromDate)>=0&&string.CompareOrdinal(row.EffectiveDueDate,toDate)<=0&&
    (!min.HasValue||row.NetValueSum>=min.Value)&&(!max.HasValue||row.NetValueSum<=max.Value)).ToList();
   BindExploreRows(rows);
   ExplorePeriodText.Text=$"Explore period: {fromDate} → {toDate}";
   MainTabs.SelectedIndex=3;
   StatusText.Text=$"Loaded all transactions due from {fromDate} through {toDate}, including completed lines.";
  }
  catch(Exception ex){StatusText.Text=$"Details load failed: {ex.Message}";}
 }

 private async void SearchMember_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null)return;
  try
  {
   var rows=await _workspace.SearchMemberAsync(MemberSearchTextBox.Text,CurrentBranchScope);
   _exploreSnapshot.Replace(rows);_snapshotCompleteInvoices.Clear();
   _snapshotFromDate=null;_snapshotToDate=null;_snapshotBranch=CurrentBranchScope;_isMemberSearchView=true;
   BindExploreRows(rows);SelectedDueDateText.Text="Member search";
   MainTabs.SelectedIndex=3;StatusText.Text=$"Search returned {rows.Count:N0} purchase lines.";
  }
  catch(Exception ex){StatusText.Text=$"Search failed: {ex.Message}";}
 }

 private void GoToDataPanel_Click(object sender,RoutedEventArgs e)=>MainTabs.SelectedIndex=1;

 private static IReadOnlyList<PurchaseLineView> BuildMemberHistoryRows(IEnumerable<PurchaseLineView> source)
 {
  var ordered=source.OrderBy(x=>x.FullTrxTime,StringComparer.Ordinal).ThenBy(x=>x.TrxDate,StringComparer.Ordinal).ThenBy(x=>x.TrxTime,StringComparer.Ordinal).ThenBy(x=>x.ItemCode,StringComparer.OrdinalIgnoreCase).ToList();
  var invoiceColors=BuildUniqueInvoiceColors(ordered.Select(x=>x.InvoiceKey));
  return ordered.Select(row=>row with { HistoryInvoiceColor=invoiceColors[row.InvoiceKey] }).ToList();
 }

 private static Dictionary<string,string> BuildUniqueInvoiceColors(IEnumerable<string> invoiceKeys)
 {
  var result=new Dictionary<string,string>(StringComparer.Ordinal);
  var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(var key in invoiceKeys.Distinct(StringComparer.Ordinal))
  {
   var attempt=0;
   string color;
   do{color=HistoryInvoiceColor(key,attempt++);}while(!used.Add(color));
   result[key]=color;
  }
  return result;
 }

 private static string HistoryInvoiceColor(string invoiceKey,int collisionAttempt=0)
 {
  // Stable FNV-1a hashing keeps the same invoice color across Details, Conclusion, Cards and History.
  uint hash=2166136261;
  foreach(var ch in invoiceKey)
  {
   unchecked
   {
    hash^=char.ToUpperInvariant(ch);
    hash*=16777619;
   }
  }
  var hue=((hash%360000)/1000.0+collisionAttempt*137.50776405003785)%360.0;
  const double saturation=0.42, lightness=0.30;
  var chroma=(1-Math.Abs(2*lightness-1))*saturation;
  var h=hue/60.0;var secondary=chroma*(1-Math.Abs(h%2-1));
  double r=0,g=0,b=0;
  if(h<1){r=chroma;g=secondary;}else if(h<2){r=secondary;g=chroma;}else if(h<3){g=chroma;b=secondary;}else if(h<4){g=secondary;b=chroma;}else if(h<5){r=secondary;b=chroma;}else{r=chroma;b=secondary;}
  var m=lightness-chroma/2;
  return $"#{(int)Math.Round((r+m)*255):X2}{(int)Math.Round((g+m)*255):X2}{(int)Math.Round((b+m)*255):X2}";
 }

 private async void HistorySearch_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null)return;
  try
  {
   var query=HistorySearchTextBox.Text.Trim();
   var rows=BuildMemberHistoryRows(await _workspace.SearchMemberAsync(query,CurrentBranchScope));
   HistoryResultsGrid.ItemsSource=rows;
   SavedPrescriptionsGrid.ItemsSource=null;
   SavedPrescriptionLinesGrid.ItemsSource=null;
   StatusText.Text=$"History search returned {rows.Count:N0} purchase lines and saved prescription snapshots.";
  }
  catch(Exception ex){StatusText.Text=$"History search failed: {ex.Message}";}
 }

 private async void OpenHistoryInvoice_Click(object sender,RoutedEventArgs e)
 {
  if(HistoryResultsGrid.SelectedItem is not PurchaseLineView selected){StatusText.Text="Select a purchase line from History first.";return;}
  await LoadCardAsync(selected.InvoiceKey);
 }

 private async void SavePrescription_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||HistoryResultsGrid.SelectedItem is not PurchaseLineView selected)
  {StatusText.Text="Select a purchase line before saving a prescription.";return;}
  try
  {
   await _workspace.SavePrescriptionAsync(selected.InvoiceKey,CurrentUser);
   SavedPrescriptionsGrid.ItemsSource=await _workspace.SearchSavedPrescriptionsAsync(HistorySearchTextBox.Text.Trim(),CurrentBranchScope);
   StatusText.Text="A snapshot of this invoice and its item lines was saved to local prescription history.";
  }
  catch(Exception ex){StatusText.Text=$"Save prescription failed: {ex.Message}";}
 }

 private async void OpenSavedPrescription_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||SavedPrescriptionsGrid.SelectedItem is not SavedPrescriptionSummary selected)
  {StatusText.Text="Select a saved prescription first.";return;}
  try
  {
   SavedPrescriptionLinesGrid.ItemsSource=await _workspace.GetSavedPrescriptionLinesAsync(selected.Id);
   StatusText.Text=$"Saved prescription from {selected.CreatedAt} opened. This is a stored snapshot, not a live invoice.";
  }
  catch(Exception ex){StatusText.Text=$"Could not open saved prescription: {ex.Message}";}
 }

 private void OpenMedicalDocuments_Click(object sender,RoutedEventArgs e)
 {
  if(HistoryResultsGrid.SelectedItem is not PurchaseLineView selected)
  {StatusText.Text="Select a customer in History first.";return;}
  ShowMedicalDocumentOptions(selected);
 }
 private void OpenMedicalDocumentsForHistory_Click(object sender,RoutedEventArgs e)
 {
  if(sender is System.Windows.Controls.Button button&&button.Tag is PurchaseLineView selected)
   ShowMedicalDocumentOptions(selected);
 }
 private void ShowMedicalDocumentOptions(PurchaseLineView customer)
 {
  if(_database is null||_session is null)return;
  var chooser=new Window{Title="Medical Documents",Owner=this,Width=430,Height=235,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,Background=System.Windows.Media.Brushes.White};
  var panel=new System.Windows.Controls.StackPanel{Margin=new Thickness(20)};
  panel.Children.Add(new System.Windows.Controls.TextBlock{Text=$"Medical documents — {customer.LoyaltyName}",FontSize=18,FontWeight=FontWeights.Bold,Margin=new Thickness(0,0,0,14)});
  var view=new System.Windows.Controls.Button{Content="View saved documents",Padding=new Thickness(12,10,12,10),Margin=new Thickness(0,0,0,9)};
  var upload=new System.Windows.Controls.Button{Content="Upload & Save",Padding=new Thickness(12,10,12,10),Margin=new Thickness(0,0,0,9)};
  view.Click+=(_,__)=>{chooser.Close();new MedicalDocumentsWindow(_database,CurrentUser,customer.Branch,customer.MembershipId,true){Owner=this}.ShowDialog();};
  upload.Click+=(_,__)=>{chooser.Close();new MedicalDocumentsWindow(_database,CurrentUser,customer.Branch,customer.MembershipId,false){Owner=this}.ShowDialog();};
  panel.Children.Add(view);panel.Children.Add(upload);chooser.Content=panel;chooser.ShowDialog();
 }

 private async void InitializeLocalDatabase_Click(object sender,RoutedEventArgs e)
 {
  if(_database is null)return;
  try
  {
   await _database.InitializeAsync();
   DatabaseLocationText.Text=_database.DatabasePath;
   await RefreshSalesRangeAsync();
   StatusText.Text="Local SQLite database is initialized and ready. Existing records were preserved.";
  }
  catch(Exception ex){StatusText.Text=$"Database initialization failed: {ex.Message}";}
 }

 private async void ChangePassword_Click(object sender,RoutedEventArgs e)
 {
  if(_authService is null||_session is null)return;
  try
  {
   if(NewPasswordBox.Password!=ConfirmNewPasswordBox.Password)throw new InvalidOperationException("New passwords do not match.");
   await _authService.LoginAsync(_session.UserId,CurrentPasswordBox.Password);
   await _authService.ResetPasswordAsync(_session.UserId,NewPasswordBox.Password);
   CurrentPasswordBox.Clear();NewPasswordBox.Clear();ConfirmNewPasswordBox.Clear();
   StatusText.Text="Password updated successfully.";
   MessageBox.Show("Your password has been updated.","Password changed",MessageBoxButton.OK,MessageBoxImage.Information);
  }
  catch(Exception ex){StatusText.Text=$"Password update failed: {ex.Message}";}
 }

 private async void OpenInvoiceCard_Click(object sender,RoutedEventArgs e)
 {
  if(sender is System.Windows.Controls.Button button&&button.Tag is string invoiceKey)
   await LoadCardAsync(invoiceKey);
 }

 private async void OpenCard_Click(object sender,RoutedEventArgs e)
 {
  if(DetailsGrid.SelectedItem is not PurchaseLineView selected){StatusText.Text="Select a purchase line first.";return;}
  await LoadCardAsync(selected.InvoiceKey);
 }

 private async Task LoadCardAsync(string invoiceKey)
 {
  if(_workspace is null)return;
  try
  {
   _activeInvoiceKey=invoiceKey;
   if(!_snapshotCompleteInvoices.Contains(invoiceKey))
   {
    var loaded=await _workspace.GetInvoiceLinesAsync(invoiceKey,CurrentBranchScope);
    if(loaded.Count==0)throw new InvalidOperationException("Invoice not found.");
    _exploreSnapshot.Merge(loaded);
    _snapshotCompleteInvoices.Add(invoiceKey);
   }
   var lines=_exploreSnapshot.GetInvoiceLines(invoiceKey);
   if(lines.Count==0)throw new InvalidOperationException("Invoice is not present in the current Explore snapshot.");
   CardLinesGrid.ItemsSource=lines;CardLinesGrid.SelectedIndex=0;
   var first=lines[0];CardTitleText.Text=$"{first.LoyaltyName} • Membership {first.MembershipId} • {first.TrxDate} {first.TrxTime}";
   CardPhoneText.Text=$"Branch: {first.Branch} | Phone: {first.LoyaltyPhone} | Invoice net: {first.NetValueSum:N2}";
   FollowUpActionComboBox.SelectedItem=first.Action??"";
   FollowUpNotesTextBox.Text=first.Notes??"";
   InvoiceDueDatePicker.SelectedDate=DateOnly.TryParse(first.EffectiveDueDate,out var due)?due.ToDateTime(TimeOnly.MinValue):null;
   MainTabs.SelectedIndex=4;StatusText.Text="Invoice card loaded.";
  }
  catch(Exception ex){StatusText.Text=$"Card load failed: {ex.Message}";}
 }

 private async Task RefreshCardFromSnapshotAsync()
 {
  if(_activeInvoiceKey is null)return;
  await LoadCardAsync(_activeInvoiceKey);
 }

 private async void SaveFollowUp_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||_activeInvoiceKey is null)return;
  try
  {
   var action=FollowUpActionComboBox.SelectedItem as string??"";
   await _workspace.SaveFollowUpAsync(_activeInvoiceKey,action,FollowUpNotesTextBox.Text,CurrentUser);
   var savedNotes=FollowUpNotesTextBox.Text.Replace("\r","").Trim();
   if(savedNotes.Length>1000)savedNotes=savedNotes[..1000];
   _exploreSnapshot.UpdateFollowUp(_activeInvoiceKey,action,savedNotes);
   await RefreshVisibleExploreRowsAsync();
   await LoadCardAsync(_activeInvoiceKey);
   StatusText.Text="Follow Up saved. Notes are refreshed in Conclusion, Details and the customer card.";
  }
  catch(Exception ex){StatusText.Text=$"Follow Up save failed: {ex.Message}";}
 }

 private async void MarkInvoiceComplete_Click(object sender,RoutedEventArgs e)=>await SetInvoiceStatusAsync("Complete");
 private async void MarkInvoiceIncomplete_Click(object sender,RoutedEventArgs e)=>await SetInvoiceStatusAsync("Incomplete");
 private async Task SetInvoiceStatusAsync(string status)
 {
  if(_workspace is null||_activeInvoiceKey is null)return;
  try{await _workspace.SetInvoiceStatusAsync(_activeInvoiceKey,status,CurrentUser);_exploreSnapshot.UpdateInvoiceStatus(_activeInvoiceKey,status);await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text=$"Invoice manually set to {status}. Manual status overrides Auto Status.";}
  catch(Exception ex){StatusText.Text=$"Status update failed: {ex.Message}";}
 }

 private async void MarkCardInvoiceComplete_Click(object sender,RoutedEventArgs e)
 {
  if(sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  await SetCardInvoiceStatusAsync(customer,"Complete");
 }
 private async void MarkCardInvoiceIncomplete_Click(object sender,RoutedEventArgs e)
 {
  if(sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  await SetCardInvoiceStatusAsync(customer,"Incomplete");
 }
 private async Task SetCardInvoiceStatusAsync(InvoiceCardSummary customer,string status)
 {
  if(_workspace is null)return;
  try
  {
   await _workspace.SetInvoiceStatusAsync(customer.InvoiceKey,status,CurrentUser);
   _exploreSnapshot.UpdateInvoiceStatus(customer.InvoiceKey,status);
   await RefreshVisibleExploreRowsAsync();
   StatusText.Text=$"Invoice for {customer.LoyaltyName} manually set to {status}. Manual status overrides Auto Status.";
  }
  catch(Exception ex){StatusText.Text=$"Could not set {customer.LoyaltyName} to {status}: {ex.Message}";}
 }

 private async void ResetInvoice_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||_activeInvoiceKey is null)return;
  if(MessageBox.Show("Delete all manual Status and Due Date overrides for this invoice and return to calculated values?","Reset invoice modifications",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
  try{await _workspace.ResetInvoiceOverridesAsync(_activeInvoiceKey);_exploreSnapshot.ResetInvoiceOverrides(_activeInvoiceKey);await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text="Invoice overrides reset. Auto Status and calculated Due Date are active again.";}
  catch(Exception ex){StatusText.Text=$"Reset failed: {ex.Message}";}
 }

 private async void ApplyInvoiceDue_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||_activeInvoiceKey is null)return;
  try
  {
   if(InvoiceDueDatePicker.SelectedDate is null)throw new InvalidOperationException("Choose a due date first.");
   var due=InvoiceDueDatePicker.SelectedDate.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   await _workspace.SetInvoiceDueDateAsync(_activeInvoiceKey,due,CurrentUser);
   _exploreSnapshot.UpdateInvoiceDueDate(_activeInvoiceKey,due);
   await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text="Modified Due Date applied to every line in this invoice.";
  }
  catch(Exception ex){StatusText.Text=$"Due date update failed: {ex.Message}";}
 }

 private async void DetailsLineStatus_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||sender is not System.Windows.Controls.CheckBox check||check.DataContext is not PurchaseLineView line)return;
  try
  {
   var status=check.IsChecked==true?"Complete":"Incomplete";
   await _workspace.SetLineStatusAsync(line.PurchaseLineKey,status,CurrentUser);
   _exploreSnapshot.UpdateLineStatus(line.PurchaseLineKey,status);
   await RefreshVisibleExploreRowsAsync();
   var invoiceLines=_exploreSnapshot.GetInvoiceLines(line.InvoiceKey);
   StatusText.Text=$"Line status saved. Invoice is {(invoiceLines.Count>0&&invoiceLines.All(x=>x.EffectiveStatus=="Complete")?"Complete":"Incomplete")} based on all its lines.";
  }
  catch(Exception ex){StatusText.Text=$"Could not update line status: {ex.Message}";}
 }

 private async void MarkLineComplete_Click(object sender,RoutedEventArgs e)=>await SetSelectedLineStatusAsync("Complete");
 private async void MarkLineIncomplete_Click(object sender,RoutedEventArgs e)=>await SetSelectedLineStatusAsync("Incomplete");
 private async Task SetSelectedLineStatusAsync(string status)
 {
  if(_workspace is null||CardLinesGrid.SelectedItem is not PurchaseLineView line)return;
  try{await _workspace.SetLineStatusAsync(line.PurchaseLineKey,status,CurrentUser);_exploreSnapshot.UpdateLineStatus(line.PurchaseLineKey,status);await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text=$"Selected line manually set to {status}.";}
  catch(Exception ex){StatusText.Text=$"Line status update failed: {ex.Message}";}
 }

 private async void ResetLineStatus_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||CardLinesGrid.SelectedItem is not PurchaseLineView line)return;
  try{await _workspace.ResetLineStatusAsync(line.PurchaseLineKey,CurrentUser);_exploreSnapshot.ResetLineStatus(line.PurchaseLineKey);await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text="Manual status override removed; Auto Status restored.";}
  catch(Exception ex){StatusText.Text=$"Line status reset failed: {ex.Message}";}
 }

 private async void ApplyLineDue_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||CardLinesGrid.SelectedItem is not PurchaseLineView line)return;
  try
  {
   if(LineDueDatePicker.SelectedDate is null)throw new InvalidOperationException("Choose a due date first.");
   var due=LineDueDatePicker.SelectedDate.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   await _workspace.SetLineDueDateAsync(line.PurchaseLineKey,due,CurrentUser);
   _exploreSnapshot.UpdateLineDueDate(line.PurchaseLineKey,due);
   await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text="Modified Due Date applied to selected purchase line.";
  }
  catch(Exception ex){StatusText.Text=$"Line due date update failed: {ex.Message}";}
 }

 private async void ResetLineDue_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||CardLinesGrid.SelectedItem is not PurchaseLineView line)return;
  try{await _workspace.ResetLineDueDateAsync(line.PurchaseLineKey,CurrentUser);_exploreSnapshot.ResetLineDueDate(line.PurchaseLineKey);await RefreshVisibleExploreRowsAsync();await RefreshCardFromSnapshotAsync();StatusText.Text="Line Modified Due Date removed; calculated Due Date restored.";}
  catch(Exception ex){StatusText.Text=$"Line due date reset failed: {ex.Message}";}
 }

 private static string NormalizeSaudiPhone(string phone)
 {
  var digits=new string((phone??"").Where(char.IsDigit).ToArray());
  if(digits.StartsWith("00",StringComparison.Ordinal))digits=digits[2..];
  if(digits.StartsWith("05",StringComparison.Ordinal)&&digits.Length==10)return "966"+digits[1..];
  if(digits.StartsWith("5",StringComparison.Ordinal)&&digits.Length==9)return "966"+digits;
  return digits;
 }
 private void OpenWhatsAppForCustomer_Click(object sender,RoutedEventArgs e)
 {
  if(sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  var phone=NormalizeSaudiPhone(customer.LoyaltyPhone);
  if(phone.Length<6){StatusText.Text="This customer does not have a valid phone number.";return;}
  var chooser=new Window{Title="Send WhatsApp Message",Owner=this,Width=390,Height=250,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,Background=System.Windows.Media.Brushes.White};
  var panel=new System.Windows.Controls.StackPanel{Margin=new Thickness(20)};
  panel.Children.Add(new System.Windows.Controls.TextBlock{Text="Send WhatsApp Message",FontSize=18,FontWeight=FontWeights.Bold,Margin=new Thickness(0,0,0,8)});
  panel.Children.Add(new System.Windows.Controls.TextBlock{Text=customer.LoyaltyName+" • "+customer.LoyaltyPhone,Margin=new Thickness(0,0,0,16),Foreground=System.Windows.Media.Brushes.Gray});
  var ar=new System.Windows.Controls.Button{Content="🇸🇦  العربية — رسالة إعادة صرف الأدوية المزمنة",Padding=new Thickness(10),Margin=new Thickness(0,0,0,8)};
  var en=new System.Windows.Controls.Button{Content="🇬🇧  English — Chronic medication refill message",Padding=new Thickness(10),Margin=new Thickness(0,0,0,8)};
  var cancel=new System.Windows.Controls.Button{Content="Cancel",Padding=new Thickness(10)};
  ar.Click+=(_,__)=>{SendPortalWhatsApp(phone,customer.LoyaltyName,"ar");chooser.Close();};
  en.Click+=(_,__)=>{SendPortalWhatsApp(phone,customer.LoyaltyName,"en");chooser.Close();};
  cancel.Click+=(_,__)=>chooser.Close();
  panel.Children.Add(ar);panel.Children.Add(en);panel.Children.Add(cancel);chooser.Content=panel;chooser.ShowDialog();
 }
 private void SendPortalWhatsApp(string phone,string customerName,string language)
 {
  var name=string.IsNullOrWhiteSpace(customerName)?"Customer":customerName;
  var message=language=="ar"
   ? $"عميلنا العزيز \"{name}\"،\n\nحان الآن موعد إعادة صرف الأدوية المزمنة الخاصة بكم.\nفي حال الرغبة بالتكرار ورفع طلب لشركة التأمين، برجاء التأكيد بـ \"نعم\" ليتم رفع الطلب.\n\nقدامكم العافية."
   : $"Dear \"{name}\",\n\nIt is now time to refill your chronic medications.\nIf you would like to repeat the medications and submit a request to your insurance company, please reply \"Yes\" so we can submit the request.\n\nWishing you good health.";
  var url="https://wa.me/"+phone+"?text="+Uri.EscapeDataString(message);
  try{Process.Start(new ProcessStartInfo(url){UseShellExecute=true});}
  catch(Exception ex){StatusText.Text=$"Could not open WhatsApp: {ex.Message}";}
 }
 private static T? FindVisualChild<T>(DependencyObject parent) where T:DependencyObject
 {
  for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);i++)
  {
   var child=System.Windows.Media.VisualTreeHelper.GetChild(parent,i);
   if(child is T match)return match;
   var nested=FindVisualChild<T>(child);if(nested is not null)return nested;
  }
  return null;
 }
 private static T? FindVisualAncestor<T>(DependencyObject child) where T:DependencyObject
 {
  var parent=System.Windows.Media.VisualTreeHelper.GetParent(child);
  while(parent is not null)
  {
   if(parent is T match)return match;
   parent=System.Windows.Media.VisualTreeHelper.GetParent(parent);
  }
  return null;
 }
 private async void SaveCardFollowUp_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  var card=FindVisualAncestor<System.Windows.Controls.Border>(button);
  if(card is null){StatusText.Text="Could not locate the customer card controls.";return;}
  var action=FindVisualChild<System.Windows.Controls.ComboBox>(card)?.SelectedItem as string??"";
  var notes=FindVisualChild<System.Windows.Controls.TextBox>(card)?.Text??"";
  try
  {
   await _workspace.SaveFollowUpAsync(customer.InvoiceKey,action,notes,CurrentUser);
   notes=notes.Replace("\r","").Trim();if(notes.Length>1000)notes=notes[..1000];
   _exploreSnapshot.UpdateFollowUp(customer.InvoiceKey,action,notes);
   await RefreshVisibleExploreRowsAsync();
   StatusText.Text="Customer Follow Up saved and refreshed.";
  }
  catch(Exception ex){StatusText.Text=$"Follow Up save failed: {ex.Message}";}
 }
 private async Task RefreshVisibleExploreRowsAsync()
 {
  List<PurchaseLineView> refreshed;
  if(!_isMemberSearchView&&_snapshotFromDate is not null&&_snapshotToDate is not null)
  {
   var fromDate=_snapshotFromDate;var toDate=_snapshotToDate;
   var min=ParseOptionalDecimal(MinValueTextBox.Text);var max=ParseOptionalDecimal(MaxValueTextBox.Text);
   refreshed=_exploreSnapshot.Rows.Where(row=>string.CompareOrdinal(row.EffectiveDueDate,fromDate)>=0&&string.CompareOrdinal(row.EffectiveDueDate,toDate)<=0&&
    (!min.HasValue||row.NetValueSum>=min.Value)&&(!max.HasValue||row.NetValueSum<=max.Value)).ToList();
  }
  else
  {
   var visibleKeys=_visibleExploreRows.Select(row=>row.PurchaseLineKey).ToHashSet(StringComparer.Ordinal);
   refreshed=_exploreSnapshot.Rows.Where(row=>visibleKeys.Contains(row.PurchaseLineKey)).ToList();
  }
  BindExploreRows(refreshed);
 }
 private async void OpenMemberHistoryForCard_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  try
  {
   HistorySearchTextBox.Text=customer.MembershipId;
   HistoryResultsGrid.ItemsSource=BuildMemberHistoryRows(await _workspace.SearchMemberAsync(customer.MembershipId,CurrentBranchScope));
   SavedPrescriptionsGrid.ItemsSource=await _workspace.SearchSavedPrescriptionsAsync(customer.MembershipId,CurrentBranchScope);
   SavedPrescriptionLinesGrid.ItemsSource=null;MainTabs.SelectedIndex=6;
   StatusText.Text=$"Member history loaded for {customer.MembershipId}.";
  }
  catch(Exception ex){StatusText.Text=$"Member history failed: {ex.Message}";}
 }
 private async void ApplyCardDueDate_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  // Resolve the picker from this card's content grid, not from an arbitrary Border ancestor.
  var cardGrid=FindVisualAncestor<System.Windows.Controls.Grid>(button);
  var picker=cardGrid is null?null:FindVisualChild<System.Windows.Controls.DatePicker>(cardGrid);
  if(picker?.SelectedDate is not DateTime selectedDate)
  {
   StatusText.Text="Choose a due date in this customer's card first.";
   return;
  }
  try
  {
   var due=selectedDate.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
   await _workspace.SetInvoiceDueDateAsync(customer.InvoiceKey,due,CurrentUser);
   _exploreSnapshot.UpdateInvoiceDueDate(customer.InvoiceKey,due);
   await RefreshAfterCardDueDateChangeAsync(customer.InvoiceKey);
   StatusText.Text=$"Modified Due Date applied to {customer.LoyaltyName}'s invoice: {selectedDate:yyyy-MM-dd}.";
  }
  catch(Exception ex){StatusText.Text=$"Due date update failed: {ex.Message}";}
 }
 private async Task RefreshAfterCardDueDateChangeAsync(string invoiceKey)
 {
  if(_workspace is null)return;
  var invoiceLines=_exploreSnapshot.GetInvoiceLines(invoiceKey);
  if(invoiceLines.Count==0)throw new InvalidOperationException("Invoice is not present in the Explore snapshot.");
  var effectiveDueDate=invoiceLines[0].EffectiveDueDate;
  if(!_isMemberSearchView&&_snapshotFromDate is not null&&_snapshotToDate is not null)
  {
   // Re-filter the already-loaded snapshot; do not reread PurchaseLines/FollowUp after a save.
   var fromDate=_snapshotFromDate;var toDate=_snapshotToDate;
   var min=ParseOptionalDecimal(MinValueTextBox.Text);var max=ParseOptionalDecimal(MaxValueTextBox.Text);
   var rows=_exploreSnapshot.Rows.Where(row=>string.CompareOrdinal(row.EffectiveDueDate,fromDate)>=0&&string.CompareOrdinal(row.EffectiveDueDate,toDate)<=0&&
    (!min.HasValue||row.NetValueSum>=min.Value)&&(!max.HasValue||row.NetValueSum<=max.Value)).ToList();
   BindExploreRows(rows);
  }
  else
  {
   // Preserve member-search and other non-date views.
   await RefreshVisibleExploreRowsAsync();
  }
 }

 private async void ResetCardDueDate_Click(object sender,RoutedEventArgs e)
 {
  if(_workspace is null||sender is not System.Windows.Controls.Button button||button.Tag is not InvoiceCardSummary customer)return;
  try
  {
   await _workspace.SetInvoiceDueDateAsync(customer.InvoiceKey,null,CurrentUser);
   _exploreSnapshot.UpdateInvoiceDueDate(customer.InvoiceKey,null);
   await RefreshAfterCardDueDateChangeAsync(customer.InvoiceKey);
   StatusText.Text="Modified Due Date reset. The calculated due date is active again.";
  }
  catch(Exception ex){StatusText.Text=$"Due date reset failed: {ex.Message}";}
 }

 private async void BackupDatabase_Click(object sender,RoutedEventArgs e)
 {
  if(_database is null||_session is null)return;
  try
  {
   if(string.Equals(_session.Role,"admin",StringComparison.OrdinalIgnoreCase))
   {
    var dialog=new SaveFileDialog{Filter="SQLite database (*.db)|*.db",FileName=$"InsuranceRefill-Backup-{DateTime.Now:yyyyMMdd-HHmm}.db",Title="Save full database backup"};
    if(dialog.ShowDialog()!=true)return;
    await _database.BackupToAsync(dialog.FileName);
    StatusText.Text=$"Full database backup created: {dialog.FileName}";
    return;
   }
   if((_session.Role=="user"||_session.Role=="branch")&&_branchCloud is not null&&!string.IsNullOrWhiteSpace(_session.Branch))
   {
    var save=new SaveFileDialog{Filter="Insurance Refill branch backup (*.irbranch)|*.irbranch",DefaultExt=".irbranch",AddExtension=true,
     FileName=$"InsuranceRefill-{_session.Branch}-Backup-{DateTime.Now:yyyyMMdd-HHmm}.irbranch",Title="Save branch database backup"};
    if(save.ShowDialog()!=true)return;
    var package=await _branchCloud.CreateLocalBackupPackageAsync(_session.Branch);
    await File.WriteAllBytesAsync(save.FileName,package.Data);
    StatusText.Text=$"Branch-only backup saved: {save.FileName} ({package.SizeBytes:N0} bytes, SHA-256 {package.Sha256}). Other branches and local accounts are excluded.";
    return;
   }
   StatusText.Text="Database backup is unavailable for this account role.";
  }
  catch(Exception ex){StatusText.Text=$"Backup failed: {ex.Message}";}
 }
 private async void RestoreDatabase_Click(object sender,RoutedEventArgs e)
 {
  if(_database is null||_session is null)return;
  try
  {
   if(string.Equals(_session.Role,"admin",StringComparison.OrdinalIgnoreCase))
   {
    var dialog=new OpenFileDialog{Filter="SQLite database (*.db)|*.db",Multiselect=false,Title="Select full database backup"};
    if(dialog.ShowDialog()!=true)return;
    if(MessageBox.Show("Restore this full database backup? All current local data will be replaced. A safety backup of the current database will be created first, then the app will close.","Confirm database restore",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
    var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"InsuranceRefill-GoogleDrive","Backups");
    Directory.CreateDirectory(folder);
    var safety=Path.Combine(folder,$"BeforeRestore-{DateTime.Now:yyyyMMdd-HHmmss}.db");
    await _database.BackupToAsync(safety);
    await _database.RestoreFromAsync(dialog.FileName);
    MessageBox.Show($"Database restored. A safety copy of the previous database is saved at:\n{safety}\n\nThe application will now close. Reopen it to sign in with the restored database accounts.","Restore complete",MessageBoxButton.OK,MessageBoxImage.Information);
    Application.Current.Shutdown();
    return;
   }
   if((_session.Role=="user"||_session.Role=="branch")&&_branchCloud is not null&&!string.IsNullOrWhiteSpace(_session.Branch))
   {
    var dialog=new OpenFileDialog{Filter="Insurance Refill branch backup (*.irbranch)|*.irbranch",Multiselect=false,Title="Select branch database backup"};
    if(dialog.ShowDialog()!=true)return;
    if(MessageBox.Show($"Restore this backup for branch {_session.Branch}? Only this branch's sales, Follow Up, overrides and saved prescriptions will be replaced. Other branches, local users, credentials and Master/Milk references will be preserved. A full safety backup is created first.",
      "Confirm branch restore",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
    var package=await File.ReadAllBytesAsync(dialog.FileName);
    await _branchCloud.ApplyLocalBackupPackageAsync(_session.Branch,package);
    await RefreshSalesRangeAsync();
    await LoadCalendarAsync();
    StatusText.Text=$"Branch {_session.Branch} data restored successfully. Other branches, local accounts and reference data were preserved.";
    return;
   }
   StatusText.Text="Database restore is unavailable for this account role.";
  }
  catch(Exception ex){StatusText.Text=$"Restore failed. Existing local data was not intentionally removed: {ex.Message}";}
 }

 private sealed record ExportFilter(DateTime? From,DateTime? To,string Status,string Action,decimal? MinValue,decimal? MaxValue);
 private sealed record ExportColumn(string Header,Func<object,object?> Value);

 private async void ExportConclusionExcel_Click(object sender,RoutedEventArgs e)=>await ExportRowsToExcelAsync("Explore Conclusion",GetConclusionExportColumns(),true);
 private async void ExportConclusionPdf_Click(object sender,RoutedEventArgs e)=>await ExportRowsToPdfAsync("Explore Conclusion",GetConclusionExportColumns(),true);
 private async void ExportDetailsExcel_Click(object sender,RoutedEventArgs e)=>await ExportRowsToExcelAsync("Explore Details",GetLineExportColumns(),false);
 private async void ExportDetailsPdf_Click(object sender,RoutedEventArgs e)=>await ExportRowsToPdfAsync("Explore Details",GetLineExportColumns(),false);
 private async void ExportCardsExcel_Click(object sender,RoutedEventArgs e)=>await ExportRowsToExcelAsync("Explore Customer Cards",GetLineExportColumns(),false);
 private async void ExportCardsPdf_Click(object sender,RoutedEventArgs e)=>await ExportRowsToPdfAsync("Explore Customer Cards",GetLineExportColumns(),false);

 private static IReadOnlyList<ExportColumn> GetConclusionExportColumns()=>
 [
  new("MembershipId",row=>GetExportValue(row,"MembershipId")),
  new("Nphies Payer Code",row=>GetExportValue(row,"NphiesPayerCode")),
  new("LoyaltyName",row=>GetExportValue(row,"LoyaltyName")),
  new("LoyaltyPhone",row=>GetExportValue(row,"LoyaltyPhone")),
  new("Lastpurchasedate",row=>GetExportValue(row,"LastPurchaseDay","TrxDate")),
  new("Sum of PreNetValue",row=>GetExportValue(row,"SumPreNetValue","InvoicePreNetSum")),
  new("EffectiveDueDate",row=>GetExportValue(row,"DueDate","EffectiveDueDate")),
  new("EffectiveStatus",row=>GetExportValue(row,"Status","EffectiveStatus")),
  new("Action",row=>GetExportValue(row,"Action")),
  new("Notes",row=>GetExportValue(row,"Notes"))
 ];

 private static IReadOnlyList<ExportColumn> GetLineExportColumns()=>
 [
  new("MembershipId",row=>GetExportValue(row,"MembershipId")),
  new("Nphies Payer Code",row=>GetExportValue(row,"NphiesPayerCode")),
  new("LoyaltyName",row=>GetExportValue(row,"LoyaltyName")),
  new("LoyaltyPhone",row=>GetExportValue(row,"LoyaltyPhone")),
  new("ItemCode",row=>GetExportValue(row,"ItemCode")),
  new("Description",row=>GetExportValue(row,"Description")),
  new("Quantity",row=>GetExportValue(row,"Quantity")),
  new("PreNetValue",row=>GetExportValue(row,"PreNetValue")),
  new("Lastpurchasedate",row=>GetExportValue(row,"TrxDate","LastPurchaseDay")),
  new("EffectiveDueDate",row=>GetExportValue(row,"EffectiveDueDate","DueDate")),
  new("EffectiveStatus",row=>GetExportValue(row,"EffectiveStatus","Status")),
  new("Action",row=>GetExportValue(row,"Action")),
  new("Notes",row=>GetExportValue(row,"Notes"))
 ];

 private ExportFilter? ShowExportOptions(string title)
 {
  var window=new Window{Title="Export options — "+title,Owner=this,Width=470,Height=520,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,Background=System.Windows.Media.Brushes.White};
  var panel=new System.Windows.Controls.StackPanel{Margin=new Thickness(20)};
  panel.Children.Add(new System.Windows.Controls.TextBlock{Text="Export options",FontSize=20,FontWeight=FontWeights.Bold,Margin=new Thickness(0,0,0,12)});
  DateTime? defaultFrom=!_isMemberSearchView?ExploreFromDatePicker.SelectedDate:null;
  DateTime? defaultTo=!_isMemberSearchView?ExploreToDatePicker.SelectedDate:null;
  if(!defaultFrom.HasValue||!defaultTo.HasValue)
  {
   var selectedDay=DateOnly.TryParseExact(SelectedDueDateText.Text,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var due)?due.ToDateTime(TimeOnly.MinValue):(DateTime?)null;
   defaultFrom??=selectedDay;defaultTo??=selectedDay;
  }
  var from=new System.Windows.Controls.DatePicker{SelectedDate=defaultFrom};
  var to=new System.Windows.Controls.DatePicker{SelectedDate=defaultTo};
  var status=new System.Windows.Controls.ComboBox{ItemsSource=new[]{"All","Complete","Incomplete"},SelectedIndex=0,Padding=new Thickness(5)};
  var action=new System.Windows.Controls.ComboBox{ItemsSource=new[]{"All"}.Concat(RefillWorkspaceService.Actions).ToList(),SelectedIndex=0,Padding=new Thickness(5)};
  var min=new System.Windows.Controls.TextBox{Text=MinValueTextBox.Text,Padding=new Thickness(6)};
  var max=new System.Windows.Controls.TextBox{Text=MaxValueTextBox.Text,Padding=new Thickness(6)};
  void AddField(string label,System.Windows.UIElement control)
  {panel.Children.Add(new System.Windows.Controls.TextBlock{Text=label,Margin=new Thickness(0,8,0,3),FontWeight=FontWeights.SemiBold});panel.Children.Add(control);}
  AddField("Period from (due date)",from);AddField("Period to (due date)",to);
  AddField("Status",status);AddField("Follow-up action",action);
  AddField("Minimum invoice net value",min);AddField("Maximum invoice net value",max);
  var buttons=new System.Windows.Controls.StackPanel{Orientation=System.Windows.Controls.Orientation.Horizontal,HorizontalAlignment=System.Windows.HorizontalAlignment.Right,Margin=new Thickness(0,18,0,0)};
  var cancel=new System.Windows.Controls.Button{Content="Cancel",Padding=new Thickness(14,7,14,7),Margin=new Thickness(0,0,8,0),IsCancel=true};
  var go=new System.Windows.Controls.Button{Content="Continue",Padding=new Thickness(14,7,14,7),IsDefault=true};
  ExportFilter? result=null;
  cancel.Click+=(_,__)=>window.DialogResult=false;
  go.Click+=(_,__)=>
  {
   try
   {
    if(!from.SelectedDate.HasValue||!to.SelectedDate.HasValue)
     throw new InvalidOperationException("Choose both Period From and Period To dates.");
    if(from.SelectedDate.Value.Date>to.SelectedDate.Value.Date)
     throw new InvalidOperationException("Period From must not be after Period To.");
    result=new ExportFilter(from.SelectedDate,to.SelectedDate,status.SelectedItem as string??"All",action.SelectedItem as string??"All",ParseOptionalDecimal(min.Text),ParseOptionalDecimal(max.Text));
    window.DialogResult=true;
   }
   catch(Exception ex){MessageBox.Show(ex.Message,"Invalid export filters",MessageBoxButton.OK,MessageBoxImage.Warning);}
  };
  buttons.Children.Add(cancel);buttons.Children.Add(go);panel.Children.Add(buttons);window.Content=panel;
  return window.ShowDialog()==true?result:null;
 }
 private static object? GetExportValue(object row,params string[] names)
 {
  foreach(var name in names){var property=row.GetType().GetProperty(name,BindingFlags.Public|BindingFlags.Instance);if(property is not null)return property.GetValue(row);}
  return null;
 }
 private static List<object> ApplyExportFilters(List<object> rows,ExportFilter filter)
 {
  return rows.Where(row=>
  {
   var due=Convert.ToString(GetExportValue(row,"DueDate","EffectiveDueDate"),CultureInfo.InvariantCulture)??"";
   if(!DateOnly.TryParseExact(due,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var dueDate))return false;
   if(filter.From.HasValue&&dueDate<DateOnly.FromDateTime(filter.From.Value))return false;
   if(filter.To.HasValue&&dueDate>DateOnly.FromDateTime(filter.To.Value))return false;
   var status=Convert.ToString(GetExportValue(row,"Status","EffectiveStatus"),CultureInfo.InvariantCulture)??"";
   if(filter.Status!="All"&&!string.Equals(status,filter.Status,StringComparison.OrdinalIgnoreCase))return false;
   var action=Convert.ToString(GetExportValue(row,"Action"),CultureInfo.InvariantCulture)??"";
   if(filter.Action!="All"&&!string.Equals(action,filter.Action,StringComparison.Ordinal))return false;
   var raw=GetExportValue(row,"SumPreNetValue","NetValueSum","InvoicePreNetSum");
   var net=raw is null?0m:Convert.ToDecimal(raw,CultureInfo.InvariantCulture);
   if(filter.MinValue.HasValue&&net<filter.MinValue.Value)return false;
   if(filter.MaxValue.HasValue&&net>filter.MaxValue.Value)return false;
   return true;
  }).ToList();
 }

 // Export must query the complete selected due-date period from SQLite. Using the visible
 // DataGrid as the source silently truncated exports to whichever day/range was last loaded.
 private async Task<List<object>> LoadExploreExportRowsAsync(ExportFilter filter,bool conclusion)
 {
  if(_workspace is null)throw new InvalidOperationException("Workspace is not ready.");
  if(!filter.From.HasValue||!filter.To.HasValue)
   throw new InvalidOperationException("Choose both Period From and Period To dates.");
  var from=filter.From.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
  var to=filter.To.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
  var lines=await _workspace.GetDueExplorePeriodSnapshotAsync(from,to,CurrentBranchScope);
  return conclusion?BuildConclusionRows(lines).Cast<object>().ToList():lines.Cast<object>().ToList();
 }

 private async Task ExportRowsToExcelAsync(string title,IReadOnlyList<ExportColumn> columns,bool conclusion)
 {
  var filter=ShowExportOptions(title);if(filter is null)return;
  try
  {
   var rows=ApplyExportFilters(await LoadExploreExportRowsAsync(filter,conclusion),filter);
   if(rows.Count==0){StatusText.Text="No rows match the selected export period and filters.";return;}
   var dialog=new SaveFileDialog{Filter="Excel Workbook (*.xlsx)|*.xlsx",FileName=title.Replace(' ','-')+"-"+DateTime.Now.ToString("yyyyMMdd-HHmm")+".xlsx"};
   if(dialog.ShowDialog()!=true)return;
   using var workbook=new XLWorkbook();var sheet=workbook.Worksheets.Add("Export");
   for(var c=0;c<columns.Count;c++){sheet.Cell(1,c+1).Value=columns[c].Header;sheet.Cell(1,c+1).Style.Font.Bold=true;sheet.Cell(1,c+1).Style.Fill.BackgroundColor=XLColor.LightBlue;}
   for(var r=0;r<rows.Count;r++)
    for(var c=0;c<columns.Count;c++)
     sheet.Cell(r+2,c+1).Value=Convert.ToString(columns[c].Value(rows[r]),CultureInfo.InvariantCulture)??"";
   sheet.SheetView.FreezeRows(1);sheet.Columns().AdjustToContents();workbook.SaveAs(dialog.FileName);
   StatusText.Text=$"Excel export created: {dialog.FileName} ({rows.Count:N0} rows).";
  }
  catch(Exception ex){StatusText.Text=$"Excel export failed: {ex.Message}";}
 }
 private async Task ExportRowsToPdfAsync(string title,IReadOnlyList<ExportColumn> columns,bool conclusion)
 {
  var filter=ShowExportOptions(title);if(filter is null)return;
  try
  {
   var rows=ApplyExportFilters(await LoadExploreExportRowsAsync(filter,conclusion),filter);
   if(rows.Count==0){StatusText.Text="No rows match the selected export period and filters.";return;}
   var dialog=new SaveFileDialog{Filter="PDF Document (*.pdf)|*.pdf",FileName=title.Replace(' ','-')+"-"+DateTime.Now.ToString("yyyyMMdd-HHmm")+".pdf"};
   if(dialog.ShowDialog()!=true)return;
   QuestPDF.Settings.License=LicenseType.Community;
   Document.Create(document=>document.Page(page=>
   {
    page.Size(PageSizes.A4.Landscape());page.Margin(18);
    page.Header().Text(title).FontSize(16).SemiBold();
    page.Content().Table(table=>
    {
     table.ColumnsDefinition(columnsDefinition=>{foreach(var _ in columns)columnsDefinition.RelativeColumn();});
     table.Header(header=>{foreach(var column in columns)header.Cell().Background(Colors.Grey.Lighten2).Padding(4).Text(column.Header).FontSize(8).SemiBold();});
     foreach(var row in rows)
      foreach(var column in columns)
       table.Cell().BorderBottom(0.4f).BorderColor(Colors.Grey.Lighten2).Padding(3).Text(Convert.ToString(column.Value(row),CultureInfo.InvariantCulture)??"").FontSize(7);
    });
    page.Footer().AlignCenter().Text(text=>{text.Span("Page ");text.CurrentPageNumber();text.Span(" / ");text.TotalPages();});
   })).GeneratePdf(dialog.FileName);
   StatusText.Text=$"PDF export created: {dialog.FileName} ({rows.Count:N0} rows).";
  }
  catch(Exception ex){StatusText.Text=$"PDF export failed: {ex.Message}";}
 }
 private static decimal? ParseOptionalDecimal(string value)
 {
  if(string.IsNullOrWhiteSpace(value))return null;
  if(decimal.TryParse(value,NumberStyles.Any,CultureInfo.CurrentCulture,out var result))return result;
  if(decimal.TryParse(value,NumberStyles.Any,CultureInfo.InvariantCulture,out result))return result;
  throw new FormatException($"'{value}' is not a valid amount.");
 }
 private static OpenFileDialog ExcelDialog(string title)=>new(){Filter="Excel Workbook (*.xlsx;*.xlsm)|*.xlsx;*.xlsm",Multiselect=false,Title=title};
}
