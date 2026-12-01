using System.Windows;
using InsuranceRefill.Core;

namespace InsuranceRefill.Desktop;

public partial class CloudSignInWindow : Window
{
    private readonly FirebaseRestClient _firebase;
    private readonly string _localRole;
    private readonly string _localBranch;

    public FirebaseIdentity? Identity { get; private set; }

    public CloudSignInWindow(FirebaseRestClient firebase,string localRole,string localBranch)
    {
        InitializeComponent();
        _firebase=firebase;
        _localRole=localRole;
        _localBranch=localBranch;
    }

    private async void SignIn_Click(object sender,RoutedEventArgs e)
    {
        SignInButton.IsEnabled=false;
        StatusText.Text="Authenticating and checking central permissions...";
        try
        {
            var identity=await _firebase.SignInAsync(EmailTextBox.Text.Trim(),PasswordInput.Password);
            var profile=await _firebase.GetUserProfileAsync(identity.UserId,identity.IdToken);
            if(profile is null||!profile.Enabled)
                throw new InvalidOperationException("This cloud account is not enabled. Contact the central Admin.");

            var expectedRole=string.Equals(_localRole,"admin",StringComparison.OrdinalIgnoreCase)?"admin":"branch";
            if(!string.Equals(profile.Role,expectedRole,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The cloud account role does not match this local application account.");

            if(expectedRole=="branch"&&!string.Equals(profile.Branch?.Trim(),_localBranch?.Trim(),StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This cloud account is assigned to a different branch.");

            Identity=identity;
            DialogResult=true;
            Close();
        }
        catch(Exception ex)
        {
            StatusText.Text=ex.Message;
            SignInButton.IsEnabled=true;
        }
    }

    private void Cancel_Click(object sender,RoutedEventArgs e)
    {
        DialogResult=false;
        Close();
    }
}
