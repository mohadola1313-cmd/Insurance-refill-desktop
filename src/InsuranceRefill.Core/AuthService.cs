using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InsuranceRefill.Core;

public sealed class AuthService(Database database)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private string? _accessToken;

    public void UseSession(UserSession? session) => _accessToken = session?.AccessToken;

    public async Task<bool> HasAdminAsync(CancellationToken ct = default)
    {
        using var doc = await PostAsync("has_admin", new { }, false, ct);
        return doc.RootElement.GetProperty("has_admin").GetBoolean();
    }

    public async Task CreateInitialAdminAsync(string userId, string password, string confirmPassword, string contact, string bootstrapSecret = "", CancellationToken ct = default)
    {
        ValidatePassword(password);
        if (password != confirmPassword) throw new InvalidOperationException("Passwords do not match.");
        if (string.IsNullOrWhiteSpace(bootstrapSecret)) throw new InvalidOperationException("Enter the one-time Supabase bootstrap secret configured by the project owner.");
        using var _ = await PostAsync("bootstrap_admin", new { user_id = NormalizeId(userId), password, contact = contact ?? "", bootstrap_secret = bootstrapSecret }, false, ct);
    }

    public async Task RegisterBranchAsync(string branch, string password, string confirmPassword, string contact, CancellationToken ct = default)
    {
        ValidatePassword(password);
        if (password != confirmPassword) throw new InvalidOperationException("Passwords do not match.");
        using var _ = await PostAsync("register_branch", new { branch = NormalizeId(branch), password, contact = contact ?? "" }, false, ct);
    }

    public async Task CreateBranchUserAsync(string branch, string password, string contact, CancellationToken ct = default)
    {
        ValidatePassword(password);
        using var _ = await PostAsync("create_branch_user", new { branch = NormalizeId(branch), password, contact = contact ?? "" }, true, ct);
    }

    public async Task<UserSession> LoginAsync(string userId, string password, CancellationToken ct = default) =>
        await LoginForCentralValidationAsync(userId, password, ct);

    public async Task<UserSession> LoginForCentralValidationAsync(string userId, string password, CancellationToken ct = default)
    {
        using var doc = await PostAsync("login", new { user_id = NormalizeId(userId), password }, false, ct);
        var root = doc.RootElement;
        var profile = root.GetProperty("profile");
        var session = root.GetProperty("session");
        var result = new UserSession(
            profile.GetProperty("user_id").GetString() ?? "",
            profile.GetProperty("role").GetString() ?? "",
            profile.GetProperty("branch").GetString() ?? "",
            profile.GetProperty("contact").GetString() ?? "",
            session.GetProperty("access_token").GetString() ?? "",
            session.GetProperty("refresh_token").GetString() ?? "");
        UseSession(result);
        return result;
    }

    public async Task<IReadOnlyList<UserSummary>> GetUsersAsync(CancellationToken ct = default)
    {
        using var doc = await PostAsync("list_users", new { }, true, ct);
        var users = new List<UserSummary>();
        foreach (var item in doc.RootElement.GetProperty("users").EnumerateArray())
            users.Add(new UserSummary(
                item.GetProperty("userId").GetString() ?? "",
                item.GetProperty("role").GetString() ?? "",
                item.GetProperty("approval").GetString() ?? "",
                item.GetProperty("branch").GetString() ?? "",
                item.GetProperty("contact").GetString() ?? "",
                item.GetProperty("createdAt").GetString() ?? ""));
        return users;
    }

    public async Task SetApprovalAsync(string userId, bool approved, CancellationToken ct = default)
    {
        using var _ = await PostAsync("set_approval", new { user_id = NormalizeId(userId), approved }, true, ct);
    }

    public async Task ResetPasswordAsync(string userId, string newPassword, CancellationToken ct = default)
    {
        ValidatePassword(newPassword);
        using var _ = await PostAsync("reset_password", new { user_id = NormalizeId(userId), new_password = newPassword }, true, ct);
    }

    private async Task<JsonDocument> PostAsync(string action, object payload, bool authenticated, CancellationToken ct)
    {
        var endpoint = $"{SupabaseIdentityOptions.ProjectUrl}/functions/v1/desktop-identity";
        var node = JsonSerializer.SerializeToNode(payload)!.AsObject();
        node["action"] = action;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("apikey", SupabaseIdentityOptions.PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            authenticated ? _accessToken ?? throw new UnauthorizedAccessException("Administrator session expired. Sign in again.")
                         : SupabaseIdentityOptions.PublishableKey);
        request.Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(body); }
        catch { throw new InvalidOperationException($"Identity service returned an invalid response (HTTP {(int)response.StatusCode})."); }
        if (!response.IsSuccessStatusCode)
        {
            var message = parsed.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
            parsed.Dispose();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"Identity request failed (HTTP {(int)response.StatusCode})." : message);
        }
        return parsed;
    }

    private static string NormalizeId(string value)
    {
        var id = (value ?? "").Trim();
        if (id.Length < 2 || id.Length > 50) throw new InvalidOperationException("User ID must contain 2 to 50 characters.");
        return id;
    }

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 6 || password.Length > 128)
            throw new InvalidOperationException("Password must contain 6 to 128 characters.");
    }
}
