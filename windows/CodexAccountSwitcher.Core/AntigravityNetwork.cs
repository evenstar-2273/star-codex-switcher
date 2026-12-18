using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// The installed Google client owns browser authorization and refresh grants.
// No shared client secrets or credentials from the user's default CLI profile.
public sealed partial class AntigravityNetwork : IAgNetwork
{
    private const string Daily = "https://daily-cloudcode-pa.googleapis.com/v1internal:";
    private const string Production = "https://cloudcode-pa.googleapis.com/v1internal:";
    private const string UserInfo = "https://www.googleapis.com/oauth2/v2/userinfo";
    private static readonly Lazy<HttpClient> Shared = new(() => new HttpClient(WindowsHttp.Handler()) {
        Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 * 1024 * 1024
    });
    private readonly HttpClient http;
    private readonly Func<string?> cliPath;
    private readonly RunCommand run;

    public AntigravityNetwork() : this(null) { }
    public AntigravityNetwork(Func<string?>? cliPath) : this(Shared.Value, cliPath) { }
    internal AntigravityNetwork(HttpClient client, Func<string?>? cliPath, RunCommand? run = null)
    {
        http = client;
        this.cliPath = cliPath ?? FindCli;
        this.run = run ?? RunAsync;
    }

    public async Task<AgCredential> AuthorizeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var login = await ExecuteCliAsync(RequireCli(), null, ct);
        return await VerifyIdentityAsync(login.Credential, ct);
    }

    public async Task<AgCredential> ValidateAsync(AgCredential credential, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Expired(credential) && credential.ExpiresAt != 0) {
            try { return await VerifyIdentityAsync(credential, ct); }
            catch (AgException ex) when (ex.NeedsAuth && ex.Message == AccessExpired) {
                credential = credential with { AccessToken = "", ExpiresAt = 0 };
            }
        }
        var renewed = await ExecuteCliAsync(RequireCli(), credential, ct);
        return await VerifyIdentityAsync(renewed.Credential, ct);
    }

    public async Task<AgRefresh> RefreshAsync(AgCredential credential, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var original = credential;
        AgQuota[] quotas = [];
        AgException? cliError = null;
        var cli = cliPath();
        if (cli != null && !string.IsNullOrWhiteSpace(credential.RefreshToken)) {
            try {
                var snapshot = await ExecuteCliAsync(cli, credential, ct);
                credential = snapshot.Credential;
                quotas = snapshot.Quotas;
            } catch (AgException ex) when (Retryable(ex) && !Expired(ex.Updated ?? credential)) {
                cliError = ex;
                credential = ex.Updated ?? credential;
            }
        } else if (Expired(credential)) {
            if (string.IsNullOrWhiteSpace(credential.RefreshToken)) throw new AgException(AccessExpired, true);
            throw new AgException(InstallCli);
        }
        if (cliError?.Updated == null && (credential.AccessToken != original.AccessToken || string.IsNullOrWhiteSpace(credential.Email)))
            credential = await VerifyIdentityAsync(credential, ct);

        string? plan = null;
        try {
            var project = ValidProject(credential.ProjectId);
            var endpoint = Daily;
            try {
                var meta = await RequestAsync(credential.AccessToken, Daily + "loadCodeAssist", Metadata(project), ct);
                var cloud = Field(meta, "cloudaicompanionProject");
                project = ValidProject(Text(cloud, "id") ?? Text(meta, "cloudaicompanionProject")) ?? project;
                if (project != null && UsesGcpTerms(meta)) endpoint = Production;
                plan = Plan(meta);
                credential = credential with { ProjectId = project };
            } catch (AgException ex) when (Retryable(ex)) {
                // Account eligibility and quota can fail independently. Keep the previous plan.
            }
            if (quotas.Length == 0) {
                var payload = new Dictionary<string, string>();
                if (project != null) payload["project"] = project;
                AgException? summaryError = null;
                try {
                    quotas = ReadBuckets(await RequestAsync(credential.AccessToken, endpoint + "retrieveUserQuotaSummary", payload, ct));
                } catch (AgException ex) when (Retryable(ex)) { summaryError = ex; }
                if (quotas.Length == 0) {
                    quotas = ReadModels(await RequestAsync(credential.AccessToken, endpoint + "fetchAvailableModels", payload, ct));
                    if (quotas.Length == 0) throw summaryError ?? cliError ?? new AgException("Antigravity 暂未返回可识别的额度，请稍后刷新。");
                }
            }
            return new AgRefresh(credential, plan, quotas);
        } catch (AgException ex) {
            throw WithCredential(ex, credential, plan);
        }
    }

    private const string AccessExpired = "Antigravity 登录已失效，请重新授权。";
    private const string TermsViolation = "Google 因违反服务条款已停用此账号的 Antigravity 服务。";
    private const string SubscriptionRequired = "当前账号缺少所需的 Antigravity 订阅，请检查套餐。";
    private static bool Retryable(AgException ex) =>
        !ex.NeedsAuth && !ex.RequiresVerification && ex.Message is not (TermsViolation or SubscriptionRequired);
    private static AgException WithCredential(AgException ex, AgCredential credential, string? plan = null) =>
        new(ex.Message, ex.NeedsAuth, credential, ex.RequiresVerification, ex.VerificationUrl, plan ?? ex.Plan);

    internal static Uri? GoogleLink(string? raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost == "google.com" || uri.IdnHost.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase)) ? uri : null;

    private static AgException? KnownError(string output, string error = "")
    {
        // Only recognize fixed signals. Provider diagnostics can contain tokens,
        // full OAuth URLs or user details and must never be displayed directly.
        var message = (output + "\n" + error).ToLowerInvariant();
        if (message.Contains("tos_violation") || message.Contains("violation of terms of service"))
            return new AgException(TermsViolation);
        if (message.Contains("invalid_grant") || message.Contains("authentication required") ||
            message.Contains("not authenticated") || message.Contains("you are not logged into antigravity"))
            return new AgException(AccessExpired, true);
        if (message.Contains("validation_required") || message.Contains("verify your account") ||
            message.Contains("validation_url") || message.Contains("validationurl")) {
            string? link = null;
            try {
                using var doc = JsonDocument.Parse(output);
                var root = doc.RootElement;
                var detail = Field(root, "error");
                foreach (var item in Items(detail, "details").Append(detail).Append(root)) {
                    var meta = Field(item, "metadata");
                    var url = Text(meta, "validation_url") ?? Text(meta, "validationUrl") ?? Text(item, "validation_url") ?? Text(item, "validationUrl");
                    if (GoogleLink(url) is { } uri) {
                        link = uri.AbsoluteUri;
                        break;
                    }
                }
                if (link == null && (Text(detail, "message") ?? Text(root, "message")) is { } raw) {
                    foreach (var word in raw.Split([' ', '\r', '\n', '\t', '"', '\'', '(', ')'], StringSplitOptions.RemoveEmptyEntries)) {
                        if (GoogleLink(word) is { } target) { link = target.AbsoluteUri; break; }
                    }
                }
            } catch (JsonException) { }
            return new AgException("请先在浏览器完成 Google 账号验证，然后刷新额度。", requiresVerification: true, verificationUrl: link);
        }
        if (message.Contains("subscription_required") || message.Contains("subscription required"))
            return new AgException(SubscriptionRequired);
        return null;
    }
    private static bool Expired(AgCredential credential) => string.IsNullOrWhiteSpace(credential.AccessToken)
        || credential.ExpiresAt > 0 && credential.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static string? ValidProject(string? project) => project?.Trim() is { Length: > 0 } id && id != "aicode-consumers" ? id : null;

    private async Task<AgCredential> VerifyIdentityAsync(AgCredential credential, CancellationToken ct)
    {
        var user = await RequestAsync(credential.AccessToken, UserInfo, null, ct);
        var email = Text(user, "email");
        if (email == null || !AntigravityExchange.EmailValid(email) || Field(user, "verified_email").ValueKind == JsonValueKind.False)
            throw new AgException("Google 未返回已验证的邮箱，请重新授权。", true);
        if (!string.IsNullOrWhiteSpace(credential.Email) && !email.Equals(credential.Email.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new AgException("授权邮箱与所选账号不一致，请使用该账号重新授权。", true);
        return credential with { Email = email, Name = Text(user, "name") ?? credential.Name };
    }

    private async Task<AgException> VerificationDetailsAsync(AgCredential credential, AgException original, CancellationToken ct)
    {
        // Some CLI versions only print "Verify your account". Ask the service
        // for the account-specific verification link, without launching it here.
        var project = ValidProject(credential.ProjectId);
        var payload = new Dictionary<string, string>();
        if (project != null) payload["project"] = project;
        foreach (var action in new[] { "loadCodeAssist", "retrieveUserQuotaSummary", "fetchAvailableModels" }) {
            try {
                await RequestAsync(credential.AccessToken, Daily + action, action == "loadCodeAssist" ? Metadata(project) : payload, ct);
            } catch (AgException ex) {
                if (ex.VerificationUrl != null || !Retryable(ex) && !ex.RequiresVerification) return ex;
                if (Retryable(ex)) break;
            }
        }
        return original;
    }

    private async Task<JsonElement> RequestAsync(string token, string url, object? payload, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(c => c <= ' ' || c >= 127))
            throw new AgException(AccessExpired, true);
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("Star-Codex-Switcher/" + typeof(AntigravityNetwork).Assembly.GetName().Version);
        if (payload != null) request.Content = JsonContent.Create(payload);
        try {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) {
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest &&
                    KnownError(await response.Content.ReadAsStringAsync(ct)) is { } known) throw known;
                throw response.StatusCode switch {
                    HttpStatusCode.Unauthorized => new AgException(AccessExpired, true),
                    HttpStatusCode.Forbidden => new AgException("Google 拒绝了访问，请在 Antigravity 中检查账号验证和使用权限。"),
                    HttpStatusCode.TooManyRequests => new AgException("Antigravity 请求过于频繁，请稍后再试。"),
                    _ => new AgException($"Google 服务请求失败（HTTP {(int)response.StatusCode}），请稍后重试。")
                };
            }
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct));
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) {
            throw new AgException("无法连接 Google 服务，请检查网络或代理设置。");
        } catch (JsonException) { throw new AgException("Google 服务返回的数据无法识别，请稍后重试。"); }
    }

    private static object Metadata(string? project)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        var metadata = new Dictionary<string, string> {
            ["ideName"] = "antigravity", ["ideType"] = "ANTIGRAVITY", ["pluginType"] = "GEMINI",
            ["platform"] = OperatingSystem.IsMacOS() ? arm ? "DARWIN_ARM64" : "DARWIN_AMD64" : "WINDOWS_AMD64"
        };
        var body = new Dictionary<string, object> { ["metadata"] = metadata, ["mode"] = "FULL_ELIGIBILITY_CHECK" };
        if (project != null) { metadata["duetProject"] = project; body["cloudaicompanionProject"] = project; }
        return body;
    }

    private static bool UsesGcpTerms(JsonElement root)
    {
        var tier = Field(root, "currentTier");
        var flag = Field(tier, "usesGcpTos");
        if (flag.ValueKind is JsonValueKind.True or JsonValueKind.False) return flag.GetBoolean();
        return Text(tier, "id") is { } id && Items(root, "allowedTiers").Any(item =>
            Text(item, "id") == id && Field(item, "usesGcpTos").ValueKind == JsonValueKind.True);
    }
}
