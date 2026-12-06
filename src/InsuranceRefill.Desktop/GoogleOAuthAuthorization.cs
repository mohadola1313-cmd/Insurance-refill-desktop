using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Util.Store;

namespace InsuranceRefill.Desktop;

/// <summary>
/// Reuses a stored Google credential when its access token is valid, refreshes it
/// when stale, and starts an interactive reauthorization only when Google rejects
/// the refresh token (for example, after the seven-day Testing-mode limit).
/// Reauthorization changes OAuth consent only; it does not change branch approval
/// or Google Drive sharing permissions.
/// </summary>
internal static class GoogleOAuthAuthorization
{
    internal static async Task<UserCredential> AuthorizeAsync(
        ClientSecrets clientSecrets,
        IEnumerable<string> scopes,
        string userId,
        IDataStore dataStore,
        CancellationToken cancellationToken)
    {
        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            clientSecrets, scopes, userId, cancellationToken, dataStore);

        if (credential.Token is not null && !credential.Token.IsStale)
            return credential;

        try
        {
            if (await credential.RefreshTokenAsync(cancellationToken))
                return credential;
        }
        catch (TokenResponseException ex) when (
            string.Equals(ex.Error?.Error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
        {
            // The refresh token is no longer valid. Reauthorize this same Google
            // identity and scope set; keep the branch registration and approvals.
        }

        await GoogleWebAuthorizationBroker.ReauthorizeAsync(credential, cancellationToken);
        if (credential.Token is null || string.IsNullOrWhiteSpace(credential.Token.AccessToken))
            throw new InvalidOperationException("Google reauthorization did not return a usable access token.");

        return credential;
    }
}
