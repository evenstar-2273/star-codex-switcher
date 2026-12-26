namespace CodexAccountSwitcher.Core;

public sealed record AgCredential(string Email, string AccessToken, string RefreshToken, long ExpiresAt = 0,
    string? ProjectId = null, string? Name = null, string? IdToken = null, string? OAuthClientId = null)
{
    public override string ToString() => "[Antigravity 登录凭据]";
}

public sealed record AgQuota(string Model, int Percent, long ResetAt = 0, string Window = "5h", string? ModelId = null);
public sealed record AgRefresh(AgCredential Credential, string? Plan, AgQuota[] Quotas,
    AgQuota[]? ModelQuotas = null, bool QuotaSummaryStale = false);
public sealed record AgAccount(Guid Id, string Email, string Name, string Plan, AgQuota[] Quotas,
    long UpdatedAt, bool Current, string Note, string[] Tags, string Group, long DeletedAt,
    string Error, bool NeedsAuth, long LastUsed, bool RequiresVerification = false, string? VerificationUrl = null,
    AgQuota[]? ModelQuotas = null, bool QuotaSummaryStale = false, string? SealedNotePassword = null);

public sealed record AgResult(AgAccount[] Accounts, string? Message = null, string? Content = null,
    bool CliAvailable = false, Guid[]? RefreshIds = null)
{
    public override string ToString() => $"Antigravity ({Accounts.Length})";
}

public sealed class AgException(string message, bool needsAuth = false, AgCredential? updated = null,
    bool requiresVerification = false, string? verificationUrl = null, string? plan = null)
    : Exception(message)
{
    public bool NeedsAuth { get; } = needsAuth;
    public AgCredential? Updated { get; } = updated;
    public bool RequiresVerification { get; } = requiresVerification;
    public string? VerificationUrl { get; } = verificationUrl;
    public string? Plan { get; } = plan;
    internal bool TransientOAuth { get; init; }
}

public interface IAgNetwork
{
    Task<AgCredential> AuthorizeAsync(CancellationToken ct);
    Task<AgCredential> ValidateAsync(AgCredential credential, CancellationToken ct);
    Task<AgRefresh> RefreshAsync(AgCredential credential, CancellationToken ct);
}

// Cancellation must not discard a refresh grant already rotated by Google.
// Existing account operations persist this credential without displaying an error.
internal sealed class AgCancellationException(AgCredential updated, CancellationToken token)
    : OperationCanceledException(token)
{
    public AgCredential Updated { get; } = updated;
}

public interface IAgDesktop
{
    Task<AgCredential> ReadLocalAsync(CancellationToken ct);
    // A fallback file can outlive the active session. Only observe the native slot.
    AgCredential? ObserveActive() => null;
    Task SwitchAsync(AgCredential credential, CancellationToken ct);
    Task SwitchKeepingWindowsAsync(AgCredential credential, CancellationToken ct) =>
        throw new AgException("当前桌面环境不支持保留窗口，请改用重启切换。");
}
