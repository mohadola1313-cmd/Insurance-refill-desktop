using System.Windows;
using InsuranceRefill.Core;

namespace InsuranceRefill.Desktop;

public partial class LoginWindow : Window
{
    private readonly AuthService _auth;
    private readonly Database _database;

    public UserSession? Session { get; private set; }

    public LoginWindow(AuthService auth, Database database)
    {
        InitializeComponent();
        _auth = auth;
        _database = database;
        UserIdBox.Focus();
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        LoginButton.IsEnabled = false;
        try
        {
            var session = await _auth.LoginForCentralValidationAsync(UserIdBox.Text, PasswordBox.Password);
            if (string.Equals(session.Role, "user", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(session.Role, "branch", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(session.Branch))
                    throw new UnauthorizedAccessException("The branch account has no branch ID.");

                var localSnapshots = new BranchCloudSnapshotService(_database);
                var backup = new GoogleDriveBackupService(_database, localSnapshots);
                var driveState = await backup.GetStateAsync(session.Branch);
                if (driveState is null)
                {
                    var setup = new BranchDriveSetupWindow(_database, localSnapshots, session.Branch) { Owner = this };
                    if (setup.ShowDialog() != true)
                        throw new UnauthorizedAccessException("Google Drive setup is required before this branch can sign in.");
                    driveState = await backup.GetStateAsync(session.Branch);
                }
                if (driveState is null)
                    throw new UnauthorizedAccessException("The branch Google Drive account could not be registered.");

                var central = new GoogleDriveCentralReferenceSyncService();
                try
                {
                    await central.ValidateBranchAccessAsync(session.Branch, driveState.Email);
                }
                catch (UnauthorizedAccessException)
                {
                    var change = MessageBox.Show(
                        "The registered Google account does not currently have approved access to the Admin Drive. If Admin has approved a new email for this branch, you can migrate the latest local database to that account now.\n\nContinue?",
                        "Branch Google account changed", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (change != MessageBoxResult.Yes) throw;

                    var setup = new BranchDriveSetupWindow(_database, localSnapshots, session.Branch, driveState.Email) { Owner = this };
                    if (setup.ShowDialog() != true)
                        throw new UnauthorizedAccessException("The branch Google Drive account was not changed.");
                    driveState = await backup.GetStateAsync(session.Branch)
                        ?? throw new UnauthorizedAccessException("The new branch Google Drive account was not saved.");
                    await central.ValidateBranchAccessAsync(session.Branch, driveState.Email);
                }

                // The central Drive registry is authoritative. Local approval is only a cache.
                await _auth.SetApprovalAsync(session.UserId, approved: true);
            }

            Session = session;
            PasswordBox.Clear();
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Sign in", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (IsVisible) LoginButton.IsEnabled = true;
        }
    }

    private void Register_Click(object sender, RoutedEventArgs e)
    {
        var window = new RegisterBranchWindow(_auth, _database) { Owner = this };
        window.ShowDialog();
    }

    private int _updateCheckInProgress;

    private async Task SetUpdateStatusAsync(string message)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            UpdateStatusText.Text = message;
            UpdateStatusText.UpdateLayout();
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (System.Threading.Interlocked.Exchange(ref _updateCheckInProgress, 1) == 1) return;
        CheckUpdatesButton.IsEnabled = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var logPath = DesktopUpdateService.GetUpdateLogPath();
        DesktopUpdateService.WriteUpdateLog("UI: Check for updates clicked.");
        try
        {
            await SetUpdateStatusAsync("Checking for a published update...");
            await Task.Delay(100);
            var service = new DesktopUpdateService();
            var installedVersion = DesktopUpdateService.GetInstalledVersion();
            DesktopUpdateService.WriteUpdateLog($"UI: Installed version is {installedVersion}.");
            var progress = new Progress<string>(message =>
            {
                UpdateStatusText.Text = message;
                DesktopUpdateService.WriteUpdateLog("Progress: " + message);
            });
            var package = await service.CheckAndDownloadAsync(installedVersion, progress, timeout.Token);
            if (package is null)
            {
                await SetUpdateStatusAsync($"You are using the latest version ({installedVersion}).");
                DesktopUpdateService.WriteUpdateLog("Result: already on latest version.");
                MessageBox.Show($"Your application is up to date.\n\nInstalled version: {installedVersion}",
                    "No update available", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DesktopUpdateService.WriteUpdateLog($"Result: update {package.Version} downloaded and verified.");
            await SetUpdateStatusAsync($"Version {package.Version} is ready to install.");
            var answer = MessageBox.Show(
                $"Version {package.Version} is available. The update package has been downloaded and verified.\n\nThe application will close, request Windows permission if needed, apply the update, and restart. Your local database and settings will not be changed.\n\nContinue?",
                "Application update", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes)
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
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            const string message = "Update check timed out after 30 seconds. Check your internet connection and try again.";
            await SetUpdateStatusAsync("Update check timed out. See diagnostic log.");
            DesktopUpdateService.WriteUpdateLog("TIMEOUT: Update check exceeded 30 seconds.");
            MessageBox.Show(message + $"\n\nDiagnostic log:\n{logPath}",
                "Update check timed out", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            await SetUpdateStatusAsync("Update cancelled.");
            DesktopUpdateService.WriteUpdateLog("Windows elevation was cancelled: " + ex);
            MessageBox.Show("Windows permission was cancelled. The current application version remains unchanged.",
                "Update cancelled", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            await SetUpdateStatusAsync("Update check failed. See diagnostic log.");
            DesktopUpdateService.WriteUpdateLog("ERROR: " + ex);
            MessageBox.Show(ex.Message + $"\n\nDiagnostic log:\n{logPath}",
                "Application update", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _updateCheckInProgress, 0);
            if (IsVisible) CheckUpdatesButton.IsEnabled = true;
            DesktopUpdateService.WriteUpdateLog("UI: Update check handler finished.");
        }
    }
}
