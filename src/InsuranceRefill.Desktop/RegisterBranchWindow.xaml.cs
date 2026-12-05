using System.IO;
using System.Windows;
using InsuranceRefill.Core;

namespace InsuranceRefill.Desktop;

public partial class RegisterBranchWindow : Window
{
    private readonly AuthService _auth;
    private readonly Database _database;

    public RegisterBranchWindow(AuthService auth, Database database)
    {
        InitializeComponent();
        _auth = auth;
        _database = database;
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        SubmitButton.IsEnabled = false;
        try
        {
            if (!File.Exists(GoogleDriveBackupService.OAuthClientPath))
                throw new InvalidOperationException(
                    "Central Google OAuth is not configured on this device. Contact the Admin; branch users cannot select or replace OAuth settings.");

            await _auth.RegisterBranchAsync(BranchBox.Text, PasswordBox.Password,
                ConfirmPasswordBox.Password, ContactBox.Text);

            var drive = new GoogleDriveBackupService(_database, new BranchCloudSnapshotService(_database));
            await drive.VerifyAndRegisterBranchAccountAsync(BranchBox.Text, EmailBox.Text);
            await drive.BackupNowAsync(BranchBox.Text);

            MessageBox.Show(
                "Google account verified, branch Drive access confirmed, and the first local/cloud backup completed. The branch registration is now waiting for Admin approval.",
                "Registration", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Registration or Google Drive setup did not complete. If the branch account was already created, finish Drive setup after Admin approval by signing in again.\n\n" + ex.Message,
                "Registration", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SubmitButton.IsEnabled = true;
        }
    }
}