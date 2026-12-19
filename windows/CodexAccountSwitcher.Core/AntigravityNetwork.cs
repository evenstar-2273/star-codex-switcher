using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// A refresh grant stays with its issuing client. An existing official login
// must not be silently migrated to an unrelated desktop OAuth registration.
public sealed partial class AntigravityNetwork : IAgNetwork
{
    private const string Daily = "https://daily-cloudcode-pa.googleapis.com/v1internal:";
    private const string Production = "https://cloudcode-pa.googleapis.com/v1internal:";
    private const string UserInfo = "https://www.googleapis.com/oauth2/v2/userinfo";
    private static string CloudCodeIdeVersion => NativeVersions.Ide;
    private const string CloudCodeBuild = "1003475615";
    private static string GoogleApiClientVersion => NativeVersions.GoogleClient;
    private const string GoogleApiNodeVersion = "22.21.1";
    private static string NativeOs => OperatingSystem.IsMacOS() ? "darwin" : "windows";
    private static string NativeArch => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
    private static readonly Lazy<HttpClient> Shared = new(() => new HttpClient(WindowsHttp.Handler()) {
        Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 * 1024 * 1024
    });
    private readonly HttpClient http;
    private readonly Func<string?> cliPath;
    private readonly RunCommand run;
    private readonly Action<string>? progress;
    private readonly AgGoogleOAuth oauth;

    public AntigravityNetwork() : this(null) { }
    public AntigravityNetwork(Func<string?>? cliPath) : this(Shared.Value, cliPath) { }
    internal AntigravityNetwork(Func<string?> cliPath, Action<string> progress)
        : this(Shared.Value, cliPath, progress: progress) { }
    internal AntigravityNetwork(HttpClient client, Func<string?>? cliPath, RunCommand? run = null,
        Action<string>? progress = null, AgGoogleOAuth? oauth = null)
    {
        http = client;
        this.cliPath = cliPath ?? FindCli;
        this.run = run ?? RunAsync;
        this.progress = progress;
        this.oauth = oauth ?? AgGoogleOAuth.Load();
    }

    public async Task<AgCredential> AuthorizeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Invoke("请在浏览器中完成 Google 授权…");
        var login = await oauth.AuthorizeAsync(http, ct);
        progress?.Invoke("正在核对 Google 账号…");
        return await VerifyIdentityAsync(login, ct);
    }

    // Cockpit's flat exports and existing local sessions omit the client ID.
    // Their refresh grants use the same default desktop registration.
    private AgCredential BindIssuer(AgCredential credential)
    {
        if (credential.OAuthClientId != null && credential.OAuthClientId != oauth.ClientId)
            throw new AgException("此账号的授权客户端不匹配，请重新授权。", true);
        return credential with { OAuthClientId = oauth.ClientId };
    }

    public async Task<AgCredential> ValidateAsync(AgCredential credential, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        credential = BindIssuer(credential);
        var earlyRefresh = NeedsRenewal(credential);
        if (!earlyRefresh) {
            try { return await VerifyIdentityAsync(credential, ct); }
            catch (AgException ex) when (ex.NeedsAuth && ex.Message == AccessExpired) { }
        }
        return await RenewVerifiedAsync(credential, ct, earlyRefresh);
    }

    private async Task<AgCredential> RenewVerifiedAsync(AgCredential credential, CancellationToken ct, bool allowValidFallback = false)
    {
        AgCredential renewed;
        try { renewed = await oauth.RenewAsync(http, BindIssuer(credential), ct); }
        catch (AgException ex) when (allowValidFallback && ex.TransientOAuth &&
            !string.IsNullOrWhiteSpace(credential.AccessToken) && credential.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30) {
            // Like Cockpit, temporary early-renewal failures do not discard an
            // access token that is still usable. Never fall back after rotation.
            return await VerifyIdentityAsync(credential, ct);
        }
        try { return await VerifyIdentityAsync(renewed, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw new AgCancellationException(renewed with { AccessToken = "", ExpiresAt = 0 }, ct);
        }
        catch (AgException ex) when (!ex.NeedsAuth && AntigravityExchange.EmailValid(renewed.Email)) {
            // Preserve a rotated refresh grant when identity lookup temporarily
            // fails. An explicit identity mismatch must never update the record.
            throw WithCredential(ex, renewed with { AccessToken = "", ExpiresAt = 0 });
        }
    }

    private static bool NeedsRenewal(AgCredential c) =>
        string.IsNullOrEmpty(c.AccessToken) || c.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 900;

    public async Task<AgRefresh> RefreshAsync(AgCredential credential, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        credential = BindIssuer(credential);
        if (NeedsRenewal(credential)) credential = await RenewVerifiedAsync(credential, ct, allowValidFallback: true);
        try { return await RefreshOnceAsync(credential, ct); }
        catch (AgException ex) when (ex.NeedsAuth && ex.Message == AccessExpired) {
            // A live token can be revoked before its recorded expiry. Retry once
            // with a renewed grant, without discarding its rotated refresh token.
            credential = ex.Updated ?? credential;
            try { credential = await RenewVerifiedAsync(credential, ct); }
            catch (OperationCanceledException cancellation) when (ct.IsCancellationRequested && cancellation is not AgCancellationException) {
                throw new AgCancellationException(credential, ct);
            }
            catch (AgException renewal) {
                throw renewal.Updated == null ? WithCredential(renewal, credential) : renewal;
            }
            return await RefreshOnceAsync(credential, ct);
        }
    }

    private async Task<AgRefresh> RefreshOnceAsync(AgCredential credential, CancellationToken ct)
    {
        AgQuota[] quotas = [];
        AgQuota[]? modelQuotas = null;
        var summaryStale = false;
        AgException? cliError = null;
        if (cliPath() is { } cli) {
            try {
                var snapshot = await ExecuteCliAsync(cli, credential, ct);
                if (snapshot.Credential.AccessToken != credential.AccessToken)
                    credential = await VerifyIdentityAsync(snapshot.Credential, ct);
                else credential = snapshot.Credential;
                quotas = snapshot.Quotas;
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw new AgCancellationException(credential, ct);
            } catch (AgException ex) {
                if (ex.Updated != null) credential = ex.Updated;
                if (ex.RequiresVerification || ex.Message is TermsViolation or SubscriptionRequired)
                    throw WithCredential(ex, credential);
                // CLI availability must not gate HTTP quota queries.
                cliError = ex;
            }
        }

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
            } catch (AgException ex) when (Retryable(ex) || ex.Message == SubscriptionRequired) {
                // Subscription metadata and model quota are separate requests.
                // A license requirement here does not establish that a Free
                // account has no model quota. Explicit verification, ToS and
                // authentication failures remain actionable.
            }
            if (quotas.Length == 0) {
                var payload = new Dictionary<string, string>();
                if (project != null) payload["project"] = project;
                AgException? modelError = null;
                var modelsSucceeded = false;
                try {
                    modelQuotas = ReadModels(await RequestAsync(credential.AccessToken, endpoint + "fetchAvailableModels", payload, ct));
                    modelsSucceeded = true;
                } catch (AgException ex) when (Retryable(ex)) { modelError = ex; }
                AgException? summaryError = null;
                try {
                    quotas = ReadBuckets(await RequestAsync(credential.AccessToken, endpoint + "retrieveUserQuotaSummary", payload, ct));
                } catch (AgException ex) when (modelsSucceeded && (Retryable(ex) || ex.Message == SubscriptionRequired)) {
                    // Cockpit treats summary-only SUBSCRIPTION_REQUIRED as a
                    // window availability limitation after model quota succeeds.
                    // Temporary summary failures also leave window availability
                    // unknown. Never turn per-model quota into a 5h/weekly bucket.
                    // Never suppress a validation URL, ToS or revoked login.
                    summaryStale = true;
                } catch (AgException ex) when (Retryable(ex)) { summaryError = ex; }
                // A successful model response may have no quota for this
                // account. Empty is a valid result when summary is also empty
                // or has only the non-authoritative subscription limitation.
                if (quotas.Length == 0 && !modelsSucceeded)
                    throw summaryError ?? modelError ?? cliError ?? new AgException("Antigravity 暂未返回可识别的额度，请稍后刷新。");
            }
            return new AgRefresh(credential, plan, quotas, modelQuotas, summaryStale);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw new AgCancellationException(credential, ct);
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
        if (url.EndsWith("loadCodeAssist", StringComparison.Ordinal)) {
            request.Headers.UserAgent.ParseAdd($"antigravity/{CloudCodeIdeVersion} {NativeOs}/{NativeArch} google-api-nodejs-client/{GoogleApiClientVersion}");
            request.Headers.Add("x-goog-api-client", "gl-node/" + GoogleApiNodeVersion);
            request.Headers.Accept.ParseAdd("*/*");
        } else if (url.EndsWith("fetchAvailableModels", StringComparison.Ordinal) || url.EndsWith("retrieveUserQuotaSummary", StringComparison.Ordinal)) {
            request.Headers.UserAgent.ParseAdd($"antigravity/{CloudCodeIdeVersion} (aidev_client; os_type={NativeOs}; arch={NativeArch}; cl={CloudCodeBuild})");
        } else request.Headers.UserAgent.ParseAdd("Star-Codex-Switcher/" + typeof(AntigravityNetwork).Assembly.GetName().Version);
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
        var metadata = new Dictionary<string, string> {
            ["ideName"] = "antigravity", ["ideType"] = "ANTIGRAVITY", ["pluginType"] = "GEMINI",
            ["ideVersion"] = CloudCodeIdeVersion,
            ["pluginVersion"] = typeof(AntigravityNetwork).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            ["updateChannel"] = "stable",
            ["platform"] = OperatingSystem.IsMacOS() ? NativeArch == "arm64" ? "DARWIN_ARM64" : "DARWIN_AMD64" : "WINDOWS_AMD64"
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
