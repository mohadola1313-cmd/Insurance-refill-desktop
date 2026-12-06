using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InsuranceRefill.Core;

public sealed class AuthService
{
    public AuthService(Database database) => ArgumentNullException.ThrowIfNull(database);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private UserSession? _session;

    public void UseSession(UserSession? session) => _session = session;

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
            session.GetProperty("refresh_token").GetString() ?? "",
            session.TryGetProperty("branch_session_id", out var branchSessionId) ? branchSessionId.GetString() ?? "" : "");
        UseSession(result);
        return result;
    }

    public async Task ValidateSessionAsync(CancellationToken ct = default)
    {
        using var doc = await PostAsync("session_check", new { branch_session_id = _session?.BranchSessionId ?? "" }, true, ct);
        var profile = doc.RootElement.GetProperty("profile");
        var active = _session ?? throw new UnauthorizedAccessException("Your session is no longer active. Sign in again.");
        if (!string.Equals(profile.GetProperty("user_id").GetString(), active.UserId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(profile.GetProperty("role").GetString(), active.Role, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(profile.GetProperty("branch").GetString() ?? "", active.Branch, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Your account permissions changed. Sign in again.");
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var session = _session;
        if (session is null || string.IsNullOrWhiteSpace(session.AccessToken)) { _session = null; return; }
        try
        {
            if (!string.IsNullOrWhiteSpace(session.BranchSessionId))
                using (await PostAsync("branch_session_release", new { branch_session_id = session.BranchSessionId }, true, ct)) { }
        }
        catch
        {
            // A missed release is safe: the server lease expires automatically after 120 seconds.
        }
        finally { _session = null; }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{SupabaseIdentityOptions.ProjectUrl}/auth/v1/logout");
        request.Headers.TryAddWithoutValidation("apikey", SupabaseIdentityOptions.PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
            throw new InvalidOperationException($"Identity logout failed (HTTP {(int)response.StatusCode}).");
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

    public async Task DeleteBranchUserAsync(string userId, CancellationToken ct = default)
    {
        using var _ = await PostAsync("delete_branch_user", new { user_id = NormalizeId(userId) }, true, ct);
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
        if (authenticated)
        {
            await RefreshTokenAsync(force: false, ct);
            var token = _session?.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
                throw new UnauthorizedAccessException("Your session expired. Sign in again.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", SupabaseIdentityOptions.PublishableKey);
        }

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
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                throw new UnauthorizedAccessException(string.IsNullOrWhiteSpace(message) ? "Your session is invalid or expired. Sign in again." : message);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? $"Identity request failed (HTTP {(int)response.StatusCode})." : message);
        }
        return parsed;
    }

    private async Task RefreshTokenAsync(bool force, CancellationToken ct)
    {
        await RefreshGate.WaitAsync(ct);
        try
        {
            var session = _session;
            if (session is null) throw new UnauthorizedAccessException("No active identity session. Sign in again.");
            var expiry = GetJwtExpiry(session.AccessToken);
            if (!force && expiry.HasValue && expiry.Value > DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds())
                return;
            if (string.IsNullOrWhiteSpace(session.RefreshToken))
                throw new UnauthorizedAccessException("Your identity session cannot be renewed. Sign in again.");

            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{SupabaseIdentityOptions.ProjectUrl}/auth/v1/token?grant_type=refresh_token");
            request.Headers.TryAddWithoutValidation("apikey", SupabaseIdentityOptions.PublishableKey);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { refresh_token = session.RefreshToken }),
                Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                _session = null;
                throw new UnauthorizedAccessException("Your identity session expired or was revoked. Sign in again.");
            }
            using var doc = JsonDocument.Parse(body);
            var access = doc.RootElement.GetProperty("access_token").GetString() ?? "";
            var refresh = doc.RootElement.GetProperty("refresh_token").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh))
            {
                _session = null;
                throw new UnauthorizedAccessException("Identity provider returned an incomplete renewed session. Sign in again.");
            }
            _session = session with { AccessToken = access, RefreshToken = refresh };
        }
        finally { RefreshGate.Release(); }
    }

    private static long? GetJwtExpiry(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var value) ? value : null;
        }
        catch { return null; }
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