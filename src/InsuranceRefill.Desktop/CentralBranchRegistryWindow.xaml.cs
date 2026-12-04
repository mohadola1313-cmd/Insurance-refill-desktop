using System.Windows;

namespace InsuranceRefill.Desktop;

public partial class CentralBranchRegistryWindow : Window
{
    private readonly GoogleDriveCentralReferenceSyncService _registry = new();

    public CentralBranchRegistryWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        try
        {
            StatusText.Text = "Connecting to the central Admin Google Drive and loading registry...";
            RegistryGrid.ItemsSource = await _registry.GetBranchRegistryAsync();
            StatusText.Text = "Central registry loaded. Only the Admin Google account can change approvals.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Registry load failed: " + ex.Message;
            MessageBox.Show(ex.Message, "Central branch registry", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RegistryGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RegistryGrid.SelectedItem is not CentralBranchRegistryEntry entry) return;
        BranchBox.Text = entry.Branch;
        EmailBox.Text = entry.GoogleEmail;
    }

    private async Task SaveAsync(string approval)
    {
        try
        {
            var branch = BranchBox.Text.Trim();
            var email = EmailBox.Text.Trim();
            if (branch.Length == 0 || email.Length == 0)
                throw new InvalidOperationException("Enter both a branch ID and its Google email.");
            StatusText.Text = approval == "approved"
                ? "Granting Viewer access and publishing Admin approval..."
                : "Updating the central branch registry...";
            await _registry.UpsertBranchAsync(branch, email, approval, GoogleDriveCentralReferenceSyncService.AdminEmail);
            await ReloadAsync();
            StatusText.Text = $"Branch {branch} saved as {approval}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Registry update failed: " + ex.Message;
            MessageBox.Show(ex.Message, "Central branch registry", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();
    private async void SavePending_Click(object sender, RoutedEventArgs e) => await SaveAsync("pending");
    private async void Approve_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Approve this branch and grant its Google account Viewer access to the Admin central folder?",
            "Approve branch", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await SaveAsync("approved");
    }
    private async void Reject_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Reject this branch and revoke its access to the Admin central folder?",
            "Reject branch", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await SaveAsync("rejected");
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        RegistryGrid.SelectedItem = null;
        BranchBox.Clear();
        EmailBox.Clear();
    }
}
