using System.IO;
using System.Windows;
using InsuranceRefill.Core;
using Microsoft.Win32;

namespace InsuranceRefill.Desktop;

public partial class BranchDriveSetupWindow : Window
{
    private readonly Database _database;
    private readonly BranchCloudSnapshotService _snapshots;
    private readonly string _branch;
    private string? _oauthSourcePath;

    public BranchDriveSetupWindow(Database database, BranchCloudSnapshotService snapshots, string branch, string? initialEmail = null)
    {
        InitializeComponent();
        _database = database;
        _snapshots = snapshots;
        _branch = branch;
        BranchText.Text = "Branch: " + branch;
        if (!string.IsNullOrWhiteSpace(initialEmail)) EmailBox.Text = initialEmail;
        Loaded += async (_, _) =>
        {
            try
            {
                var service = new GoogleDriveBackupService(_database, _snapshots);
                var state = await service.GetStateAsync(_branch);
                if (state is not null)
                {
                    EmailBox.Text = state.Email;
                    BackupStatusText.Text = "Last successful backup (UTC): " + state.LastSuccessfulBackupUtc +
                        "\nPrevious SHA-256: " + state.LastSha256;
                }
                if (File.Exists(GoogleDriveBackupService.OAuthClientPath))
                    OAuthPathBox.Text = "Saved OAuth client configuration is available";
            }
            catch (Exception ex)
            {
                BackupStatusText.Text = "Could not read backup state: " + ex.Message;
            }
        };
    }

    private void ChooseOAuth_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Google OAuth Desktop client JSON",
            Filter = "Google OAuth client JSON (*.json)|*.json",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        _oauthSourcePath = dialog.FileName;
        OAuthPathBox.Text = Path.GetFileName(dialog.FileName);
    }

    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        BackupButton.IsEnabled = false;
        BackupStatusText.Text = "Verifying Google identity and preparing the branch-only database backup...";
        try
        {
            if (!string.IsNullOrWhiteSpace(_oauthSourcePath))
            {
                var target = GoogleDriveBackupService.OAuthClientPath;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(_oauthSourcePath, target, overwrite: true);
            }
            if (!File.Exists(GoogleDriveBackupService.OAuthClientPath))
                throw new FileNotFoundException("Select the Google OAuth Desktop client JSON file.", GoogleDriveBackupService.OAuthClientPath);

            var service = new GoogleDriveBackupService(_database, _snapshots);
            var existing = await service.GetStateAsync(_branch);
            BranchDriveBackupState state;
            if (existing is not null && !string.Equals(existing.Email, EmailBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                BackupStatusText.Text = "Checking Admin approval for the new Google email and migrating the current local database...";
                state = await service.ChangeRegisteredAccountAsync(_branch, EmailBox.Text, new GoogleDriveCentralReferenceSyncService());
            }
            else
            {
                await service.VerifyAndRegisterBranchAccountAsync(_branch, EmailBox.Text);
                state = await service.BackupNowAsync(_branch);
            }
            BackupStatusText.Text = "Backup verified successfully.\nUTC: " + state.LastSuccessfulBackupUtc +
                "\nSHA-256: " + state.LastSha256;
            MessageBox.Show("Google Drive account verified and the local/cloud backup completed successfully.",
                "Backup complete", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = "Backup failed. Application access remains blocked.\n" + ex.Message;
            MessageBox.Show(ex.Message, "Google Drive backup required", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BackupButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}