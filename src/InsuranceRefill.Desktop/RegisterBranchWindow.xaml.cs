using System.IO;
using System.Windows;
using InsuranceRefill.Core;
using Microsoft.Win32;

namespace InsuranceRefill.Desktop;

public partial class RegisterBranchWindow : Window
{
    private readonly AuthService _auth;
    private readonly Database _database;
    private string? _oauthSourcePath;

    public RegisterBranchWindow(AuthService auth, Database database)
    {
        InitializeComponent();
        _auth = auth;
        _database = database;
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

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        SubmitButton.IsEnabled = false;
        try
        {
            if (string.IsNullOrWhiteSpace(_oauthSourcePath) || !File.Exists(_oauthSourcePath))
                throw new InvalidOperationException("Select the Google OAuth Desktop client JSON file first.");

            await _auth.RegisterBranchAsync(BranchBox.Text, PasswordBox.Password,
                ConfirmPasswordBox.Password, ContactBox.Text);

            var target = GoogleDriveBackupService.OAuthClientPath;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(_oauthSourcePath, target, overwrite: true);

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