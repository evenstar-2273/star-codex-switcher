using System.Net;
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

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Antigravity 网络检查失败，" + label);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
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
            if (action != "userinfo") {
                Check(request.Method == HttpMethod.Post, "查询方式");
                var payload = await request.Content!.ReadAsStringAsync(ct);
                Check(!payload.Contains("sample-"), "请求体不暴露凭据");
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

    internal static async Task RunAsync()
    {
        var handler = new FakeHandler();
        using var client = new HttpClient(handler);
        var homes = new HashSet<string>();
        var login = false;
        var fail = "";
        var version = "agy v1.5.22";
        using var cancel = new CancellationTokenSource();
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
            if (command == "login") {
                Check(!File.Exists(path) && !env.ContainsKey("AGY_CLI_NONINTERACTIVE_HEADLESS"), "浏览器授权使用空白目录");
                login = true;
            } else {
                Check(start.ArgumentList.SequenceEqual(new[] { "usage", "--json" }), "官方额度命令");
                using var payload = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
                Check(payload.RootElement.GetProperty("token").GetProperty("refresh_token").GetString() is "sample-refresh" or "sample-old", "续期凭据");
            }
            if (fail == "cancel") { cancel.Cancel(); ct.ThrowIfCancellationRequested(); }
            if (fail == "invalid") return (1, "", "invalid_grant sample-old");
            await File.WriteAllBytesAsync(path, AntigravityDesktop.SerializeCredential(Current, true), ct);
            if (fail == "verify") return (1, "", "Verify your account");
            return (0, command == "login" ? "" : Usage, "");
        });

        var ct = CancellationToken.None;
        var authorized = await cli.AuthorizeAsync(ct);
        Check(login && authorized.Email == Email && authorized.Name == "用户" && authorized.IdToken == "sample-id", "官方登录及身份确认");
        var expired = new AgCredential(Email, "", "sample-old");
        var imported = await cli.ValidateAsync(expired, ct);
        Check(imported.AccessToken == Current.AccessToken && imported.RefreshToken == Current.RefreshToken, "仅凭刷新令牌导入");
        Check((await cli.ValidateAsync(expired with { Email = "" }, ct)).Email == Email, "补齐邮箱");
        var snapshot = await cli.RefreshAsync(expired, ct);
        Check(snapshot.Plan == "ULTRA 20X" && snapshot.Credential.ProjectId == "example-project", "付费套餐及项目");
        Check(snapshot.Quotas.SequenceEqual(new[] {
            new AgQuota("Gemini", 72, 1893456000), new AgQuota("Gemini", 2, 0, "Weekly"),
            new AgQuota("Claude", 100), new AgQuota("Claude", 91, 0, "Weekly")
        }), "官方双模型双窗口与重置时间");
        var mismatch = await FailureAsync(() => cli.ValidateAsync(Current with { Email = "wrong@example.test" }, ct));
        Check(mismatch.NeedsAuth && mismatch.Updated == null, "拒绝其他账号");
        var attempts = 0;
        handler.Reply = _ => ++attempts == 1 ? (401, "sample-access") : (200, User);
        Check((await cli.ValidateAsync(Current, ct)).Email == Email && attempts == 2, "遇到 401 后用官方客户端续期并重新核对邮箱");
        fail = "cancel";
        try { await cli.AuthorizeAsync(cancel.Token); throw new InvalidOperationException("未按用户要求取消授权"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        fail = "invalid";
        var revoked = await FailureAsync(() => cli.ValidateAsync(expired, ct));
        Check(revoked.NeedsAuth && !revoked.RequiresVerification, "失效凭据");
        fail = "verify";
        handler.Reply = action => action == "userinfo" ? (200, User) : (403, Verify);
        var blocked = await FailureAsync(() => cli.ValidateAsync(expired, ct));
        Check(blocked.RequiresVerification && !blocked.NeedsAuth && blocked.Updated?.AccessToken == Current.AccessToken &&
            blocked.VerificationUrl == "https://accounts.google.com/verify?flow=example", "网页验证保留已核对的新凭据");
        fail = "";
        handler.Reply = action => action == "userinfo" ? (200, User) : (403, """{"error":{"reason":"TOS_VIOLATION"}}""");
        var terms = await FailureAsync(() => cli.RefreshAsync(expired, ct));
        Check(!terms.RequiresVerification && !terms.NeedsAuth && terms.Message.Contains("服务条款") && terms.Updated?.RefreshToken == Current.RefreshToken,
            "区分服务条款限制并保留续期结果");
        version = "1.5.21";
        Check((await FailureAsync(() => cli.AuthorizeAsync(ct))).Message.Contains("1.5.22"), "拒绝旧版本");
        Check(homes.All(home => !Directory.Exists(home)), "所有临时目录均已清理");

        var direct = new AntigravityNetwork(client, () => null, (_, _) => throw new InvalidOperationException("不应启动 CLI"));
        Check(!(await FailureAsync(() => direct.ValidateAsync(expired, ct))).NeedsAuth, "缺少 CLI 不标记为登录失效");
        handler.Reply = action => action switch {
            "loadCodeAssist" => (200, Tier.Replace("g1-ultra-tier", "g1-ultra-lite-tier")),
            "retrieveUserQuotaSummary" => (200, """
                {"groups":[{"buckets":[{"bucketId":"3p-5h","remainingFraction":0},
                  {"bucketId":"claude:weekly","remainingFraction":0.505},{"bucketId":"gemini-5h","remainingFraction":0.29},
                  {"bucketId":"gemini:weekly","remainingFraction":0.4},{"bucketId":"carbon:weekly","remainingFraction":0.7},
                  {"bucketId":"other","remainingFraction":-0.1}]}]}
                """),
            _ => throw new InvalidOperationException("无需回退")
        };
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
        Check(model.Plan == "FREE" && model.Quotas.Single() == new AgQuota("Gemini 3", 25, 0, ""), "仅模型额度不伪造周期");
        handler.Reply = _ => (200, """{"groups":[],"models":{}}""");
        var empty = await FailureAsync(() => direct.RefreshAsync(Current, ct));
        Check(!empty.NeedsAuth && empty.Message.Contains("额度"), "空额度不清空已保存的窗口");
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
        handler.Reply = _ => (401, "sample-access");
        Check((await FailureAsync(() => direct.RefreshAsync(Current, ct))).NeedsAuth, "拒绝访问令牌");
        handler.Reply = _ => throw new HttpRequestException("sample-access");
        Check(!(await FailureAsync(() => direct.RefreshAsync(Current, ct))).NeedsAuth, "断网不标记为授权失效");
        Console.WriteLine("Antigravity 浏览器授权、续期、额度与网页验证离线检查通过。");
    }
}
