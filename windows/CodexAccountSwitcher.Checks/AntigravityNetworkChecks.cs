using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;

internal static class AntigravityNetworkChecks
{
    private const string Email = "one@example.test";
    private const string User = """{"email":"one@example.test","name":"用户","verified_email":true}""";
    private const string Tier = """{"paidTier":{"id":"g1-ultra-tier"},"currentTier":{"id":"free-tier","usesGcpTos":true},"cloudaicompanionProject":{"id":"example-project"}}""";
    private const string Verify = """{"error":{"message":"Verify your account","details":[{"reason":"VALIDATION_REQUIRED","metadata":{"validation_url":"https://accounts.google.com/verify?flow=example"}}]}}""";
    private const string Usage = """
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Third party","buckets":[{"id":"3p-weekly","remaining_fraction":0.91},{"id":"claude:5h","remaining_fraction":1}]},
          {"name":"Gemini","buckets":[{"id":"gemini-weekly","remaining_fraction":0.02},
            {"id":"gemini:5h","remaining_fraction":0.724,"reset_time":"2030-01-01T00:00:00Z"},
            {"id":"missing","window":"5h"},{"id":"other","window":"1h","disabled":true,"remaining_fraction":0.1}]}
        ]}}}
        """;
    private static readonly AgCredential Current = new(Email, "sample-access", "sample-refresh", 4102444800, IdToken: "sample-id");

    private sealed class QuotaOnlyNetwork(IAgNetwork network) : IAgNetwork
    {
        public Task<AgCredential> AuthorizeAsync(CancellationToken ct) => Task.FromResult(Current);
        public Task<AgCredential> ValidateAsync(AgCredential input, CancellationToken ct) => Task.FromResult(input);
        public Task<AgRefresh> RefreshAsync(AgCredential input, CancellationToken ct) => network.RefreshAsync(input, ct);
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Antigravity 网络检查失败，" + label);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        internal readonly List<string> Actions = [];
        internal Func<string, (int, string)> Reply = action => action switch {
            "userinfo" => (200, User), "loadCodeAssist" => (200, Tier),
            _ => throw new InvalidOperationException("意外的网络请求")
        };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Check(url.Scheme == "https" && url.Query.Length == 0 && request.Headers.Authorization?.Scheme == "Bearer", "请求认证");
            Check(request.Headers.Authorization?.Parameter == Current.AccessToken, "只发送更新后的访问令牌");
            var action = url.Host == "www.googleapis.com" ? "userinfo" : url.AbsolutePath.Split(':').Last();
            Actions.Add(action);
            if (action != "userinfo") {
                Check(request.Method == HttpMethod.Post, "查询方式");
                var payload = await request.Content!.ReadAsStringAsync(ct);
                Check(!payload.Contains("sample-"), "请求体不暴露凭据");
                var os = OperatingSystem.IsMacOS() ? "darwin" : "windows";
                var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "amd64";
                var native = AntigravityNetwork.NativeVersions;
                if (action == "loadCodeAssist") {
                    Check(request.Headers.UserAgent.ToString() == $"antigravity/{native.Ide} {os}/{arch} google-api-nodejs-client/{native.GoogleClient}" &&
                        request.Headers.GetValues("x-goog-api-client").Single() == "gl-node/22.21.1" &&
                        request.Headers.Accept.ToString() == "*/*", "订阅元数据请求使用 Cockpit 原生客户端标识");
                    using var doc = JsonDocument.Parse(payload);
                    var metadata = doc.RootElement.GetProperty("metadata");
                    Check(doc.RootElement.GetProperty("mode").GetString() == "FULL_ELIGIBILITY_CHECK" &&
                        metadata.GetProperty("ideName").GetString() == "antigravity" && metadata.GetProperty("ideType").GetString() == "ANTIGRAVITY" &&
                        metadata.GetProperty("pluginType").GetString() == "GEMINI" && metadata.GetProperty("ideVersion").GetString() == native.Ide &&
                        metadata.GetProperty("pluginVersion").GetString() == typeof(AntigravityNetwork).Assembly.GetName().Version?.ToString(3) &&
                        metadata.GetProperty("updateChannel").GetString() == "stable", "订阅查询包含完整原生元数据，插件版本使用本应用版本");
                    if (payload.Contains("example-project"))
                        Check(doc.RootElement.GetProperty("cloudaicompanionProject").GetString() == "example-project" &&
                            metadata.GetProperty("duetProject").GetString() == "example-project", "真实项目上下文同时传到顶层和元数据");
                } else {
                    Check(request.Headers.UserAgent.ToString() == $"antigravity/{native.Ide} (aidev_client; os_type={os}; arch={arch}; cl=1003475615)" &&
                        !request.Headers.Contains("x-goog-api-client"), "模型与周期额度使用 Cockpit 云代码请求标识");
                }
                if (payload.Contains("example-project") && action != "loadCodeAssist")
                    Check(url.Host == "cloudcode-pa.googleapis.com", "企业项目路由");
            }
            var (code, data) = Reply(action);
            return new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(data, Encoding.UTF8, "application/json") };
        }
    }

    private static async Task<AgException> FailureAsync(Func<Task> action)
    {
        try { await action(); }
        catch (AgException error) {
            Check(!error.Message.Contains("sample-") && !error.Message.Contains("example.test"), "异常隐藏凭据");
            return error;
        }
        throw new InvalidOperationException("预期请求失败");
    }

    private const string ClientId = "test.apps.googleusercontent.com";

    private sealed class GoogleFixture : HttpMessageHandler
    {
        internal string? Challenge, Redirect;
        internal int Codes, Renewals, Identities;
        internal bool RejectIdentity, VerifyAccount, Revoke, Timeout;
        internal bool RotateGrant, IdentityOffline, RotatedGrantOffline;
        internal bool AllowOriginalAccess;
        internal int RevokeOnce, TokenStatus;
        internal string TokenError = "temporary_unavailable";
        internal Action? OnRevoked;
        internal CancellationTokenSource? CancelIdentity, CancelQuota;
        internal int RejectQuota;
        internal string? RejectQuotaAction;
        private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body;
            if (request.RequestUri?.AbsoluteUri == "https://oauth2.googleapis.com/token") {
                Check(request.Headers.UserAgent.ToString() == AgGoogleOAuth.NativeUserAgent, "令牌请求与 Cockpit 使用一致的原生客户端标识");
                Check(request.Method == HttpMethod.Post && request.Content?.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded",
                    "使用表单向 Google 令牌端点请求");
                var fields = BrowserAuthorization.Query(await request.Content!.ReadAsStringAsync(ct));
                Check(fields["client_id"] == ClientId && fields["client_secret"] == "test-only", "仅使用本项目配置的客户端");
                if (fields["grant_type"] == "authorization_code") {
                    Codes++;
                    Check(fields["redirect_uri"] == Redirect && fields["code"] == "sample-valid", "仅交换匹配回调的授权码");
                    var verifier = fields["code_verifier"];
                    Check(verifier.Length is >= 43 and <= 128 &&
                        BrowserAuthorization.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) == Challenge, "核对 S256 验证码");
                    body = """{"access_token":"sample-first","refresh_token":"1/sample-refresh","expires_in":3600,"token_type":"Bearer"}""";
                } else {
                    Renewals++;
                    Check(fields["grant_type"] == "refresh_token", "使用续期授权");
                    if (fields["refresh_token"] == "1/sample-rotated" && RotatedGrantOffline)
                        return Reply("{}", HttpStatusCode.ServiceUnavailable);
                    Check(fields["refresh_token"] == "1/sample-refresh", "续期使用原客户端和刷新令牌");
                    if (Timeout) throw new TaskCanceledException("sample-timeout");
                    if (TokenStatus > 0) return Reply(JsonSerializer.Serialize(new { error = TokenError }), (HttpStatusCode)TokenStatus);
                    if (Revoke || RevokeOnce > 0) {
                        RevokeOnce--;
                        OnRevoked?.Invoke();
                        return Reply("""{"error":"invalid_grant","error_description":"sample-old"}""", HttpStatusCode.BadRequest);
                    }
                    body = VerifyAccount || RotateGrant
                        ? """{"access_token":"sample-renewed","refresh_token":"1/sample-rotated","expires_in":3600}"""
                        : """{"access_token":"sample-renewed","expires_in":3600,"token_type":"Bearer"}""";
                }
            } else if (request.RequestUri?.Host == "daily-cloudcode-pa.googleapis.com") {
                CancelQuota?.Cancel();
                ct.ThrowIfCancellationRequested();
                if (RejectQuota > 0 && (RejectQuotaAction == null || request.RequestUri.AbsolutePath.EndsWith(RejectQuotaAction, StringComparison.Ordinal))) {
                    RejectQuota--;
                    return Reply("{}", HttpStatusCode.Unauthorized);
                }
                Check(request.Headers.Authorization?.Parameter is "sample-renewed" or "sample-first", "额度查询使用有效凭据");
                if (VerifyAccount) return Reply(Verify, HttpStatusCode.Forbidden);
                body = request.RequestUri.AbsolutePath.Split(':').Last() switch {
                    "loadCodeAssist" => """{"currentTier":{"name":"Standard"}}""",
                    "fetchAvailableModels" => """{"models":{}}""",
                    "retrieveUserQuotaSummary" => """{"groups":[{"buckets":[{"bucketId":"gemini-5h","remainingFraction":0.75}]}]}""",
                    _ => throw new InvalidOperationException("意外的额度请求")
                };
            } else {
                Check(request.RequestUri?.AbsoluteUri == "https://www.googleapis.com/oauth2/v2/userinfo" && request.Method == HttpMethod.Get,
                    "仅请求 Google 账号身份");
                Identities++;
                CancelIdentity?.Cancel();
                ct.ThrowIfCancellationRequested();
                if (IdentityOffline) throw new HttpRequestException("sample-offline");
                if (RejectIdentity) {
                    RejectIdentity = false;
                    return Reply("{}", HttpStatusCode.Unauthorized);
                }
                Check(request.Headers.Authorization?.Scheme == "Bearer" &&
                    request.Headers.Authorization?.Parameter == (Renewals > 0 && !AllowOriginalAccess ? "sample-renewed" : "sample-first"), "用最新凭据核对登录身份");
                body = User;
            }
            return Reply(body);
        }
    }

    private static async Task CheckGoogleOAuthAsync()
    {
        Check(AgGoogleOAuth.Load().ClientId == AgGoogleOAuth.DefaultClientId, "默认浏览器授权配置从嵌入资源加载");
        var handler = new GoogleFixture();
        using var client = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        Task? callback = null;
        Task Open(Uri url, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var fields = BrowserAuthorization.Query(url.Query);
            Check(url.Scheme == "https" && url.Host == "accounts.google.com" && fields["client_id"] == ClientId &&
                fields["response_type"] == "code" && fields["access_type"] == "offline", "项目浏览器授权支持离线续期");
            Check(!fields.ContainsKey("client_secret") && !fields.ContainsKey("code_verifier") &&
                fields["code_challenge_method"] == "S256" && fields["state"].Length >= 20, "浏览器请求只带验证挑战及随机状态");
            handler.Challenge = fields["code_challenge"];
            handler.Redirect = fields["redirect_uri"];
            var loopback = new Uri(handler.Redirect);
            Check(loopback.Scheme == "http" && loopback.Host == "127.0.0.1" && !loopback.IsDefaultPort && loopback.Port > 0, "使用本机动态回调端口");
            callback = Task.Run(async () => {
                using var browser = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                using var rejected = await browser.GetAsync(loopback + "?state=wrong&code=sample-invalid", ct);
                Check(!rejected.IsSuccessStatusCode && handler.Codes == 0, "拒绝不匹配的授权状态并继续监听");
                using var accepted = await browser.GetAsync(loopback + "?state=" + Uri.EscapeDataString(fields["state"]) + "&code=sample-valid", ct);
                Check(accepted.IsSuccessStatusCode, "接受正确授权回调");
            }, ct);
            return Task.CompletedTask;
        }

        AntigravityNetwork Network(Func<Uri, CancellationToken, Task> open) => new(client, () => null,
            run: (_, _) => throw new InvalidOperationException("项目客户端不应启动外部组件"),
            oauth: new AgGoogleOAuth(ClientId, "test-only", open));
        var network = Network(Open);
        var login = await network.AuthorizeAsync(ct);
        await (callback ?? throw new InvalidOperationException("未打开授权页"));
        Check(login.Email == Email && login.OAuthClientId == ClientId && handler.Codes == 1 && handler.Identities == 1, "保存签发客户端和邮箱");
        var expired = login with { ExpiresAt = 1 };
        var renewed = await network.ValidateAsync(expired, ct);
        Check(renewed.OAuthClientId == ClientId && renewed.AccessToken == "sample-renewed" && renewed.RefreshToken == "1/sample-refresh" &&
            handler.Renewals == 1 && handler.Identities == 2, "直接续期，服务端未轮换时保留原刷新令牌");
        var mismatch = await FailureAsync(() => network.ValidateAsync(expired with { OAuthClientId = "other.apps.googleusercontent.com" }, ct));
        Check(mismatch.NeedsAuth && handler.Renewals == 1 && handler.Identities == 2, "客户端不匹配时提示重新授权，不提交凭据");
        var fresh = login with { ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 960 };
        await network.RefreshAsync(fresh, ct);
        Check(handler.Renewals == 1, "距到期超过 15 分钟不提前续期");
        var soon = login with { ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 899 };
        var snapshot = await network.RefreshAsync(soon, ct);
        Check(handler.Renewals == 2 && snapshot.Credential.OAuthClientId == ClientId &&
            snapshot.Quotas.Single().Percent == 75, "临近到期提前续期，未安装组件时直查额度");
        handler.RejectIdentity = true;
        var retried = await network.ValidateAsync(login, ct);
        Check(handler.Renewals == 3 && retried.AccessToken == "sample-renewed", "身份请求返回 401 后直接续期重试");
        handler.RejectQuota = 1;
        var retriedQuota = await network.RefreshAsync(login, ct);
        Check(handler.Renewals == 4 && retriedQuota.Credential.AccessToken == "sample-renewed" &&
            retriedQuota.Quotas.Single().Percent == 75, "额度请求返回 401 后直接续期重试");
        handler.RejectQuota = 2;
        var repeated = await FailureAsync(() => network.RefreshAsync(login, ct));
        Check(handler.Renewals == 5 && repeated.NeedsAuth && handler.RejectQuota == 0, "持续返回 401 只重试一次");
        handler.VerifyAccount = true;
        var challenge = await FailureAsync(() => network.RefreshAsync(expired, ct));
        Check(challenge.RequiresVerification && !challenge.NeedsAuth &&
            challenge.VerificationUrl == "https://accounts.google.com/verify?flow=example" &&
            challenge.Updated is { AccessToken: "sample-renewed", RefreshToken: "1/sample-rotated", OAuthClientId: ClientId },
            "网页验证保留已核对的新凭据及签发客户端");
        handler.VerifyAccount = false;
        handler.RotateGrant = true;
        handler.IdentityOffline = true;
        var interrupted = await FailureAsync(() => network.ValidateAsync(expired, ct));
        Check(!interrupted.NeedsAuth && interrupted.Updated is {
            Email: Email, RefreshToken: "1/sample-rotated", AccessToken: "", ExpiresAt: 0, OAuthClientId: ClientId
        }, "续期成功后核对身份遇到断网，保留新刷新令牌并作废待验证的访问令牌");
        handler.IdentityOffline = false;
        var beforeRetry = handler.Renewals;
        handler.RejectQuota = 1;
        handler.RotatedGrantOffline = true;
        var retryUnavailable = await FailureAsync(() => network.RefreshAsync(expired, ct));
        Check(!retryUnavailable.NeedsAuth && handler.Renewals == beforeRetry + 2 && handler.RejectQuota == 0 &&
            retryUnavailable.Updated is { Email: Email, RefreshToken: "1/sample-rotated", AccessToken: "sample-renewed",
                ExpiresAt: > 0, OAuthClientId: ClientId },
            "首次续期并核对身份成功，额度 401 导致的第二次续期失败时保留已核验凭据");
        handler.RotatedGrantOffline = false;
        using (var identityCancel = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
            handler.CancelIdentity = identityCancel;
            try {
                await network.RefreshAsync(expired, identityCancel.Token);
                throw new InvalidOperationException("身份校验时没有响应取消");
            } catch (OperationCanceledException ex) when (identityCancel.IsCancellationRequested && !ct.IsCancellationRequested) {
                Check(ex.CancellationToken == identityCancel.Token && ex is AgCancellationException { Updated: {
                    Email: Email, RefreshToken: "1/sample-rotated", AccessToken: "", ExpiresAt: 0, OAuthClientId: ClientId
                } }, "轮换后取消身份校验，只保留新刷新令牌，不使用未核验的访问令牌");
            } finally { handler.CancelIdentity = null; }
        }
        using (var quotaCancel = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
            handler.CancelQuota = quotaCancel;
            try {
                await network.RefreshAsync(expired, quotaCancel.Token);
                throw new InvalidOperationException("额度查询时没有响应取消");
            } catch (OperationCanceledException ex) when (quotaCancel.IsCancellationRequested && !ct.IsCancellationRequested) {
                Check(ex.CancellationToken == quotaCancel.Token && ex is AgCancellationException { Updated: {
                    Email: Email, RefreshToken: "1/sample-rotated", AccessToken: "sample-renewed", ExpiresAt: > 0, OAuthClientId: ClientId
                } }, "轮换后取消额度查询，保留新刷新令牌和已核验的访问令牌");
            } finally { handler.CancelQuota = null; }
        }
        handler.RotateGrant = false;
        handler.Revoke = true;
        var revoked = await FailureAsync(() => network.ValidateAsync(expired, ct));
        Check(revoked.NeedsAuth && !revoked.RequiresVerification, "服务端撤销授权后需重新授权");
        handler.Revoke = false;
        handler.Timeout = true;
        var timedOut = await FailureAsync(() => network.ValidateAsync(expired, ct));
        Check(!timedOut.NeedsAuth && !timedOut.RequiresVerification, "续期超时不标记为授权失效");
        handler.Timeout = false;
        var root = SecureFiles.ResolveStorageRoot(Path.Combine(Path.GetTempPath(), "star-ag-oauth-" + Guid.NewGuid().ToString("N")));
        try {
            var manager = new AntigravityManager(root, network);
            var beforeImport = handler.Renewals;
            var imported = await manager.ExecuteAsync("import", text: JsonSerializer.Serialize(new[] {
                new { email = Email, refresh_token = login.RefreshToken }
            }), ct: ct);
            var id = imported.Accounts.Single().Id;
            Check(handler.Renewals == beforeImport + 1 && imported.RefreshIds?.Single() == id,
                "导入无客户端标识的 Cockpit 账号时直接续期并只刷新该账号");
            var again = await manager.ExecuteAsync("import", text: login.RefreshToken, ct: ct);
            Check(again.Accounts.Single().Id == id, "文本重新导入保留原签发客户端");
            var exported = (await manager.ExecuteAsync("export", [id], ct: ct)).Content!;
            Check(AntigravityExchange.Parse(exported).Single().Login.OAuthClientId == ClientId &&
                !exported.Contains("test-only"), "导出保留客户端标识但不含配置密钥");
        } finally { SecureFiles.DeleteOwnedDirectory(Path.GetDirectoryName(root)!, root); }

        var beforeCancel = (handler.Codes, handler.Renewals, handler.Identities);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = Network((_, _) => { opened.SetResult(); return Task.CompletedTask; }).AuthorizeAsync(cancel.Token);
        await opened.Task.WaitAsync(ct);
        cancel.Cancel();
        try { await waiting.WaitAsync(ct); throw new InvalidOperationException("未取消等待中的浏览器授权"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        Check((handler.Codes, handler.Renewals, handler.Identities) == beforeCancel, "取消后不交换令牌");
        var timeout = await FailureAsync(() => Network((_, _) => throw new TaskCanceledException()).AuthorizeAsync(ct));
        Check(!timeout.NeedsAuth && timeout.Message.Contains("超时") &&
            (handler.Codes, handler.Renewals, handler.Identities) == beforeCancel, "浏览器授权超时不触发令牌交换");
    }

    private static async Task CheckRenewalCompatibilityAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var login = new AgCredential(Email, "sample-first", "1/sample-refresh",
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 899, OAuthClientId: ClientId);
        AntigravityNetwork Network(HttpClient client) => new(client, () => null,
            oauth: new AgGoogleOAuth(ClientId, "test-only", (_, _) => throw new InvalidOperationException("续期不得打开浏览器")));

        foreach (var status in new[] { 408, 429, 503, 0 }) {
            var handler = new GoogleFixture { TokenStatus = status, Timeout = status == 0, AllowOriginalAccess = true };
            using var client = new HttpClient(handler);
            var network = Network(client);
            var saved = await network.ValidateAsync(login, ct);
            Check(saved.AccessToken == login.AccessToken && saved.RefreshToken == login.RefreshToken && handler.Renewals == 1,
                "暂时续期失败仍可用未到期访问令牌，且不会丢掉原刷新令牌");
            var quota = await network.RefreshAsync(login, ct);
            Check(quota.Credential.RefreshToken == login.RefreshToken && quota.Quotas.Length == 1 && handler.Renewals == 2,
                "提前续期临时失败后仍能查询额度");
            foreach (var seconds in new[] { -1, 0, 30 }) {
                var identities = handler.Identities;
                var failure = await FailureAsync(() => network.ValidateAsync(login with { ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + seconds }, ct));
                Check(!failure.NeedsAuth && failure.TransientOAuth && handler.Identities == identities,
                    "访问令牌已到期或不足安全余量时不得回退使用");
            }
            var mismatch = await FailureAsync(() => network.ValidateAsync(login with { Email = "other@example.test" }, ct));
            Check(mismatch.NeedsAuth && mismatch.Updated == null, "提前续期回退仍核对邮箱，不接受跨账号身份");
        }

        var recoverable = new GoogleFixture { RevokeOnce = 1 };
        using (var client = new HttpClient(recoverable)) {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var saved = await Network(client).ValidateAsync(login, ct);
            Check(recoverable.Renewals == 2 && saved.AccessToken == "sample-renewed" && watch.ElapsedMilliseconds >= 450,
                "首次 invalid_grant 延迟 500 毫秒确认一次，成功不误判撤销");
        }
        var revoked = new GoogleFixture { Revoke = true };
        using (var client = new HttpClient(revoked)) {
            var failure = await FailureAsync(() => Network(client).ValidateAsync(login, ct));
            Check(failure.NeedsAuth && revoked.Renewals == 2 && revoked.Identities == 0 && failure.Updated == null,
                "持续 invalid_grant 只确认一次，第二次撤销必须重新授权，不回退未到期令牌");
        }
        foreach (var status in new[] { 400, 503 }) {
            var invalidClient = new GoogleFixture { TokenStatus = status, TokenError = "invalid_client" };
            using var client = new HttpClient(invalidClient);
            var failure = await FailureAsync(() => Network(client).ValidateAsync(login, ct));
            Check(!failure.TransientOAuth && invalidClient.Renewals == 1 && invalidClient.Identities == 0,
                "明确客户端错误不能伪装成暂时失败后继续使用旧令牌");
        }
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
            var cancelled = new GoogleFixture { Revoke = true, OnRevoked = () => cancellation.CancelAfter(50) };
            using var client = new HttpClient(cancelled);
            try {
                await Network(client).ValidateAsync(login, cancellation.Token);
                throw new InvalidOperationException("撤销确认等待应可以取消");
            } catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !ct.IsCancellationRequested) {
                Check(cancelled.Renewals == 1 && cancelled.Identities == 0, "取消停止撤销确认，不执行第二次续期也不误报失效");
            }
        }
    }

    private static async Task CheckModelQuotaBeforeSummaryAsync()
    {
        const string metadata = """{"currentTier":{"id":"free-tier"}}""";
        const string models = """{"models":{"gemini-free":{"displayName":"Gemini Free","quotaInfo":{"remainingFraction":0.75,"resetTime":"2030-01-01T00:00:00Z"}},"claude-free":{"displayName":"Claude Free","quotaInfo":{"remainingFraction":0.5}}}}""";
        const string subscription = """{"error":{"message":"Subscription required","details":[{"reason":"SUBSCRIPTION_REQUIRED"}]}}""";
        const string terms = """{"error":{"details":[{"reason":"TOS_VIOLATION"}]}}""";
        const string window = """{"groups":[{"buckets":[{"bucketId":"gemini-5h","remainingFraction":0.2}]}]}""";
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);
        var network = new AntigravityNetwork(client, () => null,
            oauth: new AgGoogleOAuth(ClientId, "test-only", (_, _) => throw new InvalidOperationException("额度检查不得打开浏览器")));
        var ct = CancellationToken.None;
        foreach (var metadataRestricted in new[] { false, true }) {
            handler.Actions.Clear();
            handler.Reply = action => action switch {
                "loadCodeAssist" => metadataRestricted ? (403, subscription) : (200, metadata),
                "fetchAvailableModels" => (200, models),
                "retrieveUserQuotaSummary" => (403, subscription),
                _ => throw new InvalidOperationException("意外的接口")
            };
            var result = await network.RefreshAsync(Current, ct);
            Check(handler.Actions.SequenceEqual(new[] { "loadCodeAssist", "fetchAvailableModels", "retrieveUserQuotaSummary" }),
                "按 Cockpit 先读取模型，再查询周期摘要");
            Check(result.Plan == (metadataRestricted ? null : "FREE") && result.Quotas.Length == 0 &&
                result.QuotaSummaryStale && result.ModelQuotas!.SequenceEqual(new[] {
                new AgQuota("Gemini Free", 75, 1893456000, "", "gemini-free"), new AgQuota("Claude Free", 50, 0, "", "claude-free")
            }), "Free模型明细独立保存并保留真实模型ID，不被摘要订阅限制覆盖，也不冒充周期额度");
        }

        foreach (var emptyModels in new[] { """{"models":{}}""", """{"models":{"gemini-free":{"displayName":"Gemini Free"}}}""",
            """{"models":{"gemini-free":{"displayName":null,"quotaInfo":{"remainingFraction":null,"remaining_fraction":null,"resetTime":null,"reset_time":null}}}}""" }) {
            foreach (var restrictedSummary in new[] { false, true }) {
                handler.Reply = action => action switch {
                    "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, emptyModels),
                    "retrieveUserQuotaSummary" => restrictedSummary ? (403, subscription) : (200, """{"groups":[]}"""),
                    _ => throw new InvalidOperationException()
                };
                var empty = await network.RefreshAsync(Current, ct);
                Check(empty.Plan == "FREE" && empty.Quotas.Length == 0 && empty.ModelQuotas is { Length: 0 } &&
                    empty.QuotaSummaryStale == restrictedSummary,
                    "Free 模型请求成功但无额度且摘要为空或单独限制订阅时，应正常返回空额度");
            }
        }
        handler.Reply = action => action switch {
            "loadCodeAssist" => (200, "{}"), "fetchAvailableModels" => (200, """{"models":{}}"""),
            "retrieveUserQuotaSummary" => (403, subscription), _ => throw new InvalidOperationException()
        };
        Check((await network.RefreshAsync(Current, ct)).Plan == null, "无套餐元数据的账号不能因空额度被硬标成 Free");

        var root = SecureFiles.ResolveStorageRoot(Path.Combine(Path.GetTempPath(), "star-ag-empty-quota-" + Guid.NewGuid().ToString("N")));
        try {
            var manager = new AntigravityManager(root, new QuotaOnlyNetwork(network));
            var account = (await manager.ExecuteAsync("authorize", ct: ct)).Accounts.Single();
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (403, subscription),
                _ => throw new InvalidOperationException()
            };
            Check((await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single().Error.Contains("订阅"),
                "合成账号先记录真实模型订阅错误");
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, """{"models":{}}"""),
                "retrieveUserQuotaSummary" => (403, subscription), _ => throw new InvalidOperationException()
            };
            var refreshed = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
            Check(refreshed.Id == account.Id && refreshed.Plan == "FREE" && refreshed.Quotas.Length == 0 &&
                refreshed.UpdatedAt > account.UpdatedAt && refreshed.Error == "" && !refreshed.NeedsAuth && !refreshed.RequiresVerification,
                "正常空额度要写入刷新时间、保留 Free、清除之前的订阅误报且不禁用切换");
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, """{"models":{}}"""),
                "retrieveUserQuotaSummary" => (503, "{}"), _ => throw new InvalidOperationException()
            };
            var failed = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
            Check(failed.Error.Length == 0 && failed.QuotaSummaryStale && failed.ModelQuotas is { Length: 0 } && failed.Plan == "FREE",
                "模型成功且摘要临时失败时保留正常登录，并标记周期额度未更新");

            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, models),
                "retrieveUserQuotaSummary" => (200, window), _ => throw new InvalidOperationException()
            };
            var cached = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
            Check(cached.Quotas.Length == 1 && cached.ModelQuotas is { Length: 2 } && cached.Error.Length == 0 && !cached.QuotaSummaryStale,
                "模型明细和周期额度分别保存");
            foreach (var summaryFailure in new[] { 403, 503 }) {
                handler.Reply = action => action switch {
                    "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, models),
                    "retrieveUserQuotaSummary" => (summaryFailure, summaryFailure == 403 ? subscription : "{}"),
                    _ => throw new InvalidOperationException()
                };
                var stale = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
                Check(stale.Error.Length == 0 && stale.QuotaSummaryStale && stale.Quotas.SequenceEqual(cached.Quotas) &&
                    stale.ModelQuotas!.SequenceEqual(cached.ModelQuotas!), "摘要订阅限制或临时失败保留旧周期，模型明细独立更新");
            }
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (403, "{}"),
                "retrieveUserQuotaSummary" => (200, window), _ => throw new InvalidOperationException()
            };
            var summaryOnly = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
            Check(summaryOnly.Error.Length == 0 && !summaryOnly.QuotaSummaryStale && summaryOnly.ModelQuotas!.SequenceEqual(cached.ModelQuotas!),
                "模型请求失败但周期摘要成功时保留历史模型明细");
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, """{"models":{}}"""),
                "retrieveUserQuotaSummary" => (200, """{"groups":[]}"""), _ => throw new InvalidOperationException()
            };
            var cleared = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
            Check(cleared.Quotas.Length == 0 && cleared.ModelQuotas is { Length: 0 } && !cleared.QuotaSummaryStale && cleared.Error.Length == 0,
                "模型及摘要成功返回空数据时分别清空缓存，不伪装为未更新");
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, models),
                "retrieveUserQuotaSummary" => (200, window), _ => throw new InvalidOperationException()
            };
            cached = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
            foreach (var malformed in new[] { "null", "[]", "{}", """{"models":[]}""", """{"models":null}""",
                """{"models":{"gemini":null}}""", """{"models":{"gemini":[]}}""", """{"models":{"gemini":{"quotaInfo":[]}}}""",
                """{"models":{"gemini":{"displayName":123}}}""",
                """{"models":{"gemini":{"quotaInfo":{"remainingFraction":"0.5"}}}}""",
                """{"models":{"gemini":{"quotaInfo":{"remaining_fraction":false}}}}""",
                """{"models":{"gemini":{"quotaInfo":{"resetTime":1893456000}}}}""",
                """{"models":{"gemini":{"quotaInfo":{"reset_time":{}}}}}""" }) {
                foreach (var restrictedSummary in new[] { false, true }) {
                    handler.Reply = action => action switch {
                        "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, malformed),
                        "retrieveUserQuotaSummary" => restrictedSummary ? (403, subscription) : (200, """{"groups":[]}"""),
                        _ => throw new InvalidOperationException()
                    };
                    var rejected = (await manager.ExecuteAsync("refresh", [account.Id], ct: ct)).Accounts.Single();
                    Check(rejected.Error.Length > 0 && rejected.UpdatedAt == cached.UpdatedAt &&
                        rejected.Quotas.SequenceEqual(cached.Quotas) && rejected.ModelQuotas!.SequenceEqual(cached.ModelQuotas!) &&
                        !rejected.NeedsAuth && !rejected.RequiresVerification,
                        "畸形HTTP200不是正常空额度，摘要为空或限制订阅时必须保留上次额度和更新时间");
                }
                handler.Reply = action => action switch {
                    "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, malformed),
                    "retrieveUserQuotaSummary" => (200, window), _ => throw new InvalidOperationException()
                };
                var fallback = await network.RefreshAsync(Current, ct);
                Check(fallback.Quotas.Single() == new AgQuota("Gemini", 20) && fallback.ModelQuotas == null && !fallback.QuotaSummaryStale,
                    "模型响应畸形时仍接受摘要接口明确返回的有效额度，并保留历史模型明细");
            }
            var legacy = cached with { Quotas = [cached.Quotas[0], new AgQuota("Gemini Legacy", 42, 0, "")], ModelQuotas = null };
            SecureFiles.AtomicWrite(Path.Combine(root, "antigravity", "accounts.json"),
                JsonSerializer.SerializeToUtf8Bytes(new[] { new { Account = legacy, Login = Current } }));
            var migrated = (await manager.ExecuteAsync("list", ct: ct)).Accounts.Single();
            Check(migrated.Quotas.SequenceEqual(cached.Quotas) && migrated.ModelQuotas!.Single() == new AgQuota("Gemini Legacy", 42, 0, "") &&
                migrated.QuotaSummaryStale, "读取旧版空Window模型缓存时迁移到明细，保留真实周期，不伪造或丢失额度");
            await manager.ExecuteAsync("edit", [account.Id], """{"note":"兼容性检查"}""", ct);
            var reloaded = (await new AntigravityManager(root, new QuotaOnlyNetwork(network)).ExecuteAsync("list", ct: ct)).Accounts.Single();
            Check(reloaded.Quotas.SequenceEqual(migrated.Quotas) && reloaded.ModelQuotas!.SequenceEqual(migrated.ModelQuotas!),
                "旧缓存迁移保存后重新加载仍保持周期和模型分离");
        } finally { SecureFiles.DeleteOwnedDirectory(Path.GetDirectoryName(root)!, root); }

        foreach (var endpoint in new[] { "fetchAvailableModels", "retrieveUserQuotaSummary" }) {
            foreach (var (body, verification) in new[] { (Verify, true), (terms, false),
                ("""{"error":{"message":"Subscription required","details":[{"reason":"SUBSCRIPTION_REQUIRED","metadata":{"validation_url":"https://accounts.google.com/verify"}}]}}""", true) }) {
                handler.Actions.Clear();
                handler.Reply = action => action == endpoint ? (403, body) : action switch {
                    "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (200, models),
                    "retrieveUserQuotaSummary" => (200, window), _ => throw new InvalidOperationException()
                };
                var failure = await FailureAsync(() => network.RefreshAsync(Current, ct));
                Check(failure.RequiresVerification == verification && !failure.NeedsAuth && failure.Updated != null &&
                    (verification ? failure.VerificationUrl?.StartsWith("https://accounts.google.com/verify") == true : failure.Message.Contains("服务条款")),
                    "模型或摘要的网页验证与停用限制必须保留，含订阅文案的验证链接优先处理");
                Check(endpoint != "fetchAvailableModels" || !handler.Actions.Contains("retrieveUserQuotaSummary"),
                    "模型接口明确拒绝后不能用摘要接口绕过限制");
            }
        }

        handler.Actions.Clear();
        handler.Reply = action => action switch {
            "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (403, subscription),
            _ => throw new InvalidOperationException("模型接口明确订阅拒绝后不应查询摘要")
        };
        var denied = await FailureAsync(() => network.RefreshAsync(Current, ct));
        Check(denied.Message.Contains("订阅") && !denied.RequiresVerification && !denied.NeedsAuth,
            "模型接口真实订阅拒绝不能当作摘要的假性错误忽略");

        foreach (var summaryAllowed in new[] { false, true }) {
            handler.Reply = action => action switch {
                "loadCodeAssist" => (200, metadata), "fetchAvailableModels" => (403, """{"error":{"message":"Permission denied"}}"""),
                "retrieveUserQuotaSummary" => summaryAllowed ? (200, window) : (403, subscription),
                _ => throw new InvalidOperationException()
            };
            if (summaryAllowed) {
                var result = await network.RefreshAsync(Current, ct);
                Check(result.Quotas.Single() == new AgQuota("Gemini", 20), "模型普通403时仍接受官方摘要明确返回的有效额度");
            } else {
                var failure = await FailureAsync(() => network.RefreshAsync(Current, ct));
                Check(failure.Message.Contains("订阅"), "模型未成功时，摘要的明确订阅拒绝仍保留");
            }
        }

        var revokedHandler = new GoogleFixture { RejectQuota = 2, RejectQuotaAction = "fetchAvailableModels" };
        using var revokedClient = new HttpClient(revokedHandler);
        var revokedNetwork = new AntigravityNetwork(revokedClient, () => null,
            oauth: new AgGoogleOAuth(ClientId, "test-only", (_, _) => throw new InvalidOperationException("额度检查不得打开浏览器")));
        var revoked = await FailureAsync(() => revokedNetwork.RefreshAsync(new AgCredential(Email, "sample-first",
            "1/sample-refresh", 4102444800, OAuthClientId: ClientId), ct));
        Check(revoked.NeedsAuth && revokedHandler.Renewals == 1 && revokedHandler.RejectQuota == 0 &&
            revoked.Updated?.AccessToken == "sample-renewed", "模型401只续期重试一次，持续失效不能被摘要有效额度掩盖，并保留续期结果");
    }

    private static void CheckNativeVersions()
    {
        var root = Path.Combine(Path.GetTempPath(), "star-ag-native-metadata-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(root, "resources", "app");
        var package = Path.Combine(app, "package.json");
        var product = Path.Combine(app, "product.json");
        var google = Path.Combine(app, "node_modules", "google-auth-library", "package.json");
        Directory.CreateDirectory(Path.GetDirectoryName(google)!);
        var defaults = new AntigravityNetwork.NativeVersionInfo("2.25.0", "10.3.0");
        Check(AntigravityNetwork.ReadNativeVersions([app]) == defaults, "未安装桌面客户端时原生请求版本使用默认值");
        File.WriteAllText(package, """{"version":"2.35.0"}""");
        File.WriteAllText(product, """{"ideVersion":"2.36.0","version":"1.108.0"}""");
        File.WriteAllText(google, """{"version":"10.4.0"}""");
        Check(AntigravityNetwork.ReadNativeVersions([app]) == new AntigravityNetwork.NativeVersionInfo("2.36.0", "10.4.0"),
            "优先使用产品版本和已安装Google客户端版本");
        File.WriteAllText(product, "[]");
        File.WriteAllText(google, """{"version":"10.4.0\r\nInjected: value"}""");
        Check(AntigravityNetwork.ReadNativeVersions([app]) == new AntigravityNetwork.NativeVersionInfo("2.35.0", "10.3.0"),
            "无效产品元数据和请求头注入版本安全回退");
        File.WriteAllText(package, """{"version":"1.108.0"}""");
        Check(AntigravityNetwork.ReadNativeVersions([app]) == defaults, "原生协议版本保持Cockpit最小兼容版本");
        foreach (var invalid in new[] { "null", "[]", "{}", "{", "{\"version\":123}", "{\"version\":\"garbage\"}", new string(' ', 1024 * 1024 + 1) }) {
            File.WriteAllText(package, invalid);
            Check(AntigravityNetwork.ReadNativeVersions([app]) == defaults, "畸形或超大版本文件不会阻断网络查询");
        }
        Check(AntigravityNetwork.NormalizeDesktopVersion("2.36.0.0") == "2.36.0" &&
            AntigravityNetwork.NormalizeDesktopVersion("2.36.0") == "2.36.0" &&
            AntigravityNetwork.NormalizeDesktopVersion("2.36.0\r\nInjected: value") == null &&
            AntigravityNetwork.NormalizeDesktopVersion("2.36") == null,
            "Windows原生产品版本规范化为三段并拒绝无效版本");
    }

    internal static async Task RunAsync()
    {
        CheckNativeVersions();
        await CheckGoogleOAuthAsync();
        await CheckRenewalCompatibilityAsync();
        await CheckModelQuotaBeforeSummaryAsync();
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);
        var homes = new HashSet<string>();
        var queried = 0;
        var version = "agy v1.5.22";
        var issuer = new AgGoogleOAuth(ClientId, "test-only", (_, _) => throw new InvalidOperationException("刷新额度不应请求浏览器授权"));
        var cli = new AntigravityNetwork(client, () => "test-agy", async (start, ct) => {
            var env = start.Environment;
            var home = start.WorkingDirectory;
            Check(env["HOME"] == home && env["USERPROFILE"] == home && env["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] == "1", "独立登录目录");
            Check(!env.ContainsKey("GEMINI_API_KEY") && !env.ContainsKey("GOOGLE_APPLICATION_CREDENTIALS"), "不继承其他登录方式");
            Check(!env.ContainsKey("JETSKI_OAUTH_TOKEN") && !env.ContainsKey("ANTIGRAVITY_GEMINI_DIR") &&
                !env.ContainsKey("ANTIGRAVITY_APP_DATA_DIR") && !env.ContainsKey("ANTIGRAVITY_USER_DATA_DIR"), "不继承桌面端登录或目录");
            Check(!start.UseShellExecute && start.ArgumentList.All(s => !s.Contains("sample-")), "命令行不包含凭据");
            var path = Path.Combine(home, ".gemini", "antigravity-cli", "antigravity-oauth-token");
            var command = start.ArgumentList[0];
            if (command == "--version") {
                Check(homes.Add(home) && !File.Exists(path), "版本检查前未写入账号");
                return (0, version, "");
            }
            Check(homes.Contains(home), "使用当前临时目录");
            Check(start.ArgumentList.SequenceEqual(new[] { "usage", "--json" }) &&
                env["AGY_CLI_NONINTERACTIVE_HEADLESS"] == "1", "组件仅用于无交互额度查询");
            using var payload = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
            Check(payload.RootElement.GetProperty("token").GetProperty("access_token").GetString() == Current.AccessToken,
                "额度查询使用当前账号");
            queried++;
            return (0, Usage, "");
        }, oauth: issuer);

        var ct = CancellationToken.None;
        var validated = await cli.ValidateAsync(Current, ct);
        Check(homes.Count == 0 && validated.Email == Email && validated.OAuthClientId == ClientId,
            "旧账号绑定当前授权客户端，验证不启动已安装的组件");
        var snapshot = await cli.RefreshAsync(Current, ct);
        Check(queried == 1 && snapshot.Credential.OAuthClientId == ClientId, "官方组件仅查额度，保留原签发客户端");
        Check(snapshot.Plan == "ULTRA 20X" && snapshot.Credential.ProjectId == "example-project", "付费套餐及项目");
        Check(snapshot.Quotas.SequenceEqual(new[] {
            new AgQuota("Gemini", 72, 1893456000), new AgQuota("Gemini", 2, 0, "Weekly"),
            new AgQuota("Claude", 100), new AgQuota("Claude", 91, 0, "Weekly")
        }), "官方双模型双窗口与重置时间");
        var mismatch = await FailureAsync(() => cli.ValidateAsync(Current with { Email = "wrong@example.test" }, ct));
        Check(mismatch.NeedsAuth && mismatch.Updated == null, "拒绝其他账号");
        version = "1.5.21";
        var direct = new AntigravityNetwork(client, () => null, (_, _) => throw new InvalidOperationException("不应启动 CLI"), oauth: issuer);
        handler.Reply = action => action switch {
            "loadCodeAssist" => (200, Tier.Replace("g1-ultra-tier", "g1-ultra-lite-tier")),
            "fetchAvailableModels" => (200, """{"models":{}}"""),
            "retrieveUserQuotaSummary" => (200, """
                {"groups":[{"buckets":[{"bucketId":"3p-5h","remainingFraction":0},
                  {"bucketId":"claude:weekly","remainingFraction":0.505},{"bucketId":"gemini-5h","remainingFraction":0.29},
                  {"bucketId":"gemini:weekly","remainingFraction":0.4},{"bucketId":"carbon:weekly","remainingFraction":0.7},
                  {"bucketId":"other","remainingFraction":-0.1}]}]}
                """),
            _ => throw new InvalidOperationException("无需回退")
        };
        var fallback = await cli.RefreshAsync(Current, ct);
        Check(queried == 1 && fallback.Quotas.Length == 5, "组件版本过低时回退网页额度，不强制安装");
        Check(homes.All(home => !Directory.Exists(home)), "所有临时目录均已清理");
        var summary = await direct.RefreshAsync(Current, ct);
        Check(summary.Plan == "ULTRA 5X" && summary.Quotas.SequenceEqual(new[] {
            new AgQuota("Gemini", 29), new AgQuota("Gemini", 40, 0, "Weekly"), new AgQuota("Claude", 0),
            new AgQuota("Claude", 50, 0, "Weekly"), new AgQuota("Gemini 4 Carbon", 70, 0, "Weekly")
        }), "网页额度与套餐解析");
        handler.Reply = action => action switch {
            "loadCodeAssist" => (200, """{"currentTier":{"name":"Standard"},"allowedTiers":[{"id":"g1-ultra-tier"}]}"""),
            "retrieveUserQuotaSummary" => (403, """{"error":{"message":"Permission denied"}}"""),
            _ => (200, """{"models":{"gemini-3":{"displayName":"Gemini 3","quotaInfo":{"remainingFraction":0.25}}}}""")
        };
        var model = await direct.RefreshAsync(Current, ct);
        Check(model.Plan == "FREE" && model.Quotas.Length == 0 && model.QuotaSummaryStale &&
            model.ModelQuotas!.Single() == new AgQuota("Gemini 3", 25, 0, "", "gemini-3"), "仅模型额度保存到明细，不冒充周期额度");
        handler.Reply = _ => (200, """{"groups":[],"models":{}}""");
        var empty = await direct.RefreshAsync(Current, ct);
        Check(empty.Quotas.Length == 0 && empty.Plan == null, "接口明确返回空额度时应成功，并保持未知套餐为未知");
        handler.Reply = _ => (403, Verify.Replace("accounts.google.com", "accounts.google.com.example.test"));
        var invalidUrl = await FailureAsync(() => direct.RefreshAsync(Current, ct));
        Check(invalidUrl.RequiresVerification && invalidUrl.VerificationUrl == null, "拒绝伪装验证地址");
        handler.Reply = _ => (403, """{"error":{"message":"Verify your account"}}""");
        var notice = await FailureAsync(() => direct.RefreshAsync(Current, ct));
        Check(notice.RequiresVerification && !notice.NeedsAuth, "只有验证提示语言也能区分");
        handler.Reply = action => action == "loadCodeAssist" ? (200, """{"currentTier":{"name":"Standard"}}""")
            : (403, """{"error":{"message":"Verify your account (https://accounts.google.com/check)"}}""");
        var embedded = await FailureAsync(() => direct.RefreshAsync(Current, ct));
        Check(embedded.RequiresVerification && embedded.VerificationUrl == "https://accounts.google.com/check" && embedded.Plan == "FREE",
            "网页验证时提取错误提示内的 Google 地址，并保留已识别套餐");
        handler.Reply = _ => (403, """{"error":{"details":[{"reason":"VALIDATION_REQUIRED"}]}}""");
        Check((await FailureAsync(() => direct.RefreshAsync(Current, ct))).RequiresVerification, "只有验证原因代码也能区分");
        handler.Reply = _ => (403, """{"error":{"reason":"TOS_VIOLATION"}}""");
        var terms = await FailureAsync(() => direct.RefreshAsync(Current, ct));
        Check(!terms.RequiresVerification && !terms.NeedsAuth && terms.Message.Contains("服务条款"), "服务条款限制不误判成凭据失效");
        handler.Reply = _ => throw new HttpRequestException("sample-access");
        Check(!(await FailureAsync(() => direct.RefreshAsync(Current, ct))).NeedsAuth, "断网不标记为授权失效");
        Console.WriteLine("Antigravity 浏览器授权、续期、额度与网页验证离线检查通过。");
    }
}
