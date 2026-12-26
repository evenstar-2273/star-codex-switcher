using System.Text.Json;
using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;

internal static class AntigravityManagerChecks
{
    private const string First = "demo+1@example.invalid";
    private const string Second = "demo2@example.invalid";
    private const string Pending = "pending@example.invalid";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static AgCredential Login(string email, string suffix = "initial") =>
        new(email, "fake-access-" + suffix, "1/fake-refresh-" + suffix,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600, "demo-project", "测试用户", "fake-identity");

    private static AgRefresh Quota(AgCredential login) =>
        new(login, "ULTRA", [new("Gemini", 95), new("Gemini", 30, 0, "Weekly"), new("Claude", 80)]);

    private sealed class FakeNetwork : IAgNetwork
    {
        public AgCredential Authorized = Login(First);
        public Func<AgCredential, Task<AgCredential>> Validate = credential => Task.FromResult(credential);
        public Func<AgCredential, Task<AgRefresh>> Refresh = credential => Task.FromResult(Quota(credential));
        public Task<AgCredential> AuthorizeAsync(CancellationToken ct) => Task.FromResult(Authorized);
        public Task<AgCredential> ValidateAsync(AgCredential credential, CancellationToken ct) => Validate(credential);
        public Task<AgRefresh> RefreshAsync(AgCredential credential, CancellationToken ct) => Refresh(credential);
    }

    private sealed class FakeDesktop : IAgDesktop
    {
        public int Attempts;
        public Func<AgCredential?> Observe = () => null;
        public AgCredential? ObserveActive() => Observe();
        public int Kept;
        public Task SwitchKeepingWindowsAsync(AgCredential credential, CancellationToken ct)
        {
            Kept++; return SwitchAsync(credential, ct);
        }
        public AgException? Failure;
        public Task<AgCredential> ReadLocalAsync(CancellationToken ct) => Task.FromResult(Login(First));
        public Task SwitchAsync(AgCredential credential, CancellationToken ct)
        {
            Attempts++;
            if (Failure != null) throw Failure;
            return Task.CompletedTask;
        }
    }

    private static AgAccount Row(AgResult state, string email = First) =>
        state.Accounts.Single(item => item.Email.Equals(email, StringComparison.OrdinalIgnoreCase));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void NoSecrets(string value)
    {
        foreach (var secret in new[] { "fake-access", "1/fake-refresh", "fake-identity", "fake-password" })
            Check(!value.Contains(secret, StringComparison.OrdinalIgnoreCase), "结果或错误泄露了登录信息。");
    }

    private static async Task Reject(Task<AgResult> action, string reason)
    {
        try { await action.WaitAsync(Timeout); }
        catch (AgException e) { NoSecrets(e.Message); return; }
        throw new InvalidOperationException(reason);
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ag-manager-").FullName;
        try {
            var network = new FakeNetwork();
            var desktop = new FakeDesktop();
            var manager = new AntigravityManager(root, network, desktop);
            var file = Path.Combine(root, "antigravity", "accounts.json");
            var unrelated = Path.Combine(root, "codex.fixture");
            File.WriteAllText(unrelated, "unchanged");
            Check((await manager.ExecuteAsync("list")).Accounts.Length == 0 && !File.Exists(file),
                "空账号列表不应写入账号文件。");
            await Reject(manager.ExecuteAsync("cli", text: unrelated), "不应接受非 agy 程序路径。");
            var agy = Path.Combine(root, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(agy, "test fixture only");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(agy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Check((await manager.ExecuteAsync("cli", text: agy)).CliAvailable, "应能保存自定义 CLI 路径。");
            var local = await manager.ExecuteAsync("local");
            var first = Row(local).Id;
            Check(local.RefreshIds?.SequenceEqual([first]) == true && Row(local).Quotas.Length == 0,
                "本地导入应先保存账号，并只为本次登录排队刷新。");
            local = await manager.ExecuteAsync("refresh", local.RefreshIds);
            Check(!Row(local).Current && Row(local).Quotas.Length == 3 && Row(local).Plan == "ULTRA",
                "本地导入应读取多模型额度，不能根据回退文件推断当前登录。");
            Check(Row(await manager.ExecuteAsync("switch", [first])).Current, "确认切换后才标记当前账号。");
            NoSecrets(JsonSerializer.Serialize(local));
            NoSecrets(Login(First).ToString());

            await CheckExchange(manager, network, first);
            var second = Row(await manager.ExecuteAsync("list"), Second).Id;
            await CheckSwitch(manager, network, desktop, first, second);
            await CheckVerification(manager, network, desktop, first);
            await CheckCancelledRotation(manager, network, desktop, root, first);
            await CheckDeletion(manager, network, first, second);
            var reloaded = await new AntigravityManager(root, network, desktop).ExecuteAsync("list");
            Check(reloaded.Accounts.All(a => a.Id != second) && Row(reloaded).Id == first && reloaded.CliAvailable,
                "重启后不应恢复彻底删除的账号。");
            Check(File.ReadAllText(unrelated) == "unchanged", "不应改动 Codex 数据。");
            await CheckDamagedStore(manager, file);
            Console.WriteLine("Antigravity 账号导入导出、切换、验证、并发与回收站检查通过。");
        } finally { SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root); }
    }

    private static async Task CheckExchange(AntigravityManager manager, FakeNetwork network, Guid first)
    {
        foreach (var invalid in new[] { "[]", "{", "null", """{"email":"非法邮箱","refresh_token":"1/fake-refresh"}""",
                     """{"email":"empty@example.invalid"}""", """{"refresh_token":"1/fake-refresh","tags":[23]}""",
                     """{"oauth_client_id":"first","token":{"refresh_token":"1/fake-refresh","oauth_client_id":"second"}}""" })
            await Reject(manager.ExecuteAsync("import", text: invalid), "无效导入应被拒绝。");

        var pending = Row(await manager.ExecuteAsync("import", text: Pending), Pending);
        Check(pending.NeedsAuth && pending.Quotas.Length == 0, "待授权账号不能有可用额度。");
        await Reject(manager.ExecuteAsync("switch", [pending.Id]), "待授权账号不允许切换。");
        var refreshOnly = false;
        network.Validate = input => {
            if (input.RefreshToken.EndsWith("invalid", StringComparison.Ordinal)) throw new AgException("授权已过期。", true);
            refreshOnly = input is { AccessToken.Length: 0, ExpiresAt: 0, IdToken: null, RefreshToken: "1/fake-refresh-import" };
            return Task.FromResult(Login(Second, "import"));
        };
        var imported = await manager.ExecuteAsync("import", text: """
            {"accounts":[
              {"email":"demo2@example.invalid","token":{"refresh_token":"1/fake-refresh-import",
               "access_token":"fake-access-different","id_token":"fake-identity","expiry_timestamp":4102444800},
               "account_password":"fake-password","tags":["开发","开发","test"],"notes":"  原备注 ","group":"项目A"},
              {"refresh_token":"1/fake-refresh-invalid"}
            ]}
            """);
        var second = Row(imported, Second);
        Check(refreshOnly, "外部 JSON 只能通过刷新凭据确认身份，不应信任附带的访问令牌和 ID 信息。");
        Check(imported.Accounts.Length == 3 && imported.Message!.Contains("1 条未导入") &&
            second.Note == "原备注" && second.Group == "项目A" && second.Tags.SequenceEqual(["开发", "test"]),
            "批量导入应独立报告失败并保留元数据。");
        NoSecrets(JsonSerializer.Serialize(imported));
        await Reject(manager.ExecuteAsync("import",
            text: """{"email":"demo+1@example.invalid","refresh_token":"1/fake-refresh-import"}"""),
            "服务确认的邮箱不一致时应拒绝覆盖。");
        network.Validate = _ => throw new IOException("fake-password fake-access");
        await Reject(manager.ExecuteAsync("import", text: "1/fake-refresh-failed"), "底层异常不应直出。");
        var saved = await manager.ExecuteAsync("import", text: First.ToUpperInvariant());
        Check(Row(saved).Id == first && !Row(saved).NeedsAuth && Row(saved).Current,
            "同一邮箱不区分大小写，空授权不能覆盖原登录。");
        var edited = await manager.ExecuteAsync("edit", [first, second.Id],
            """{"note":"新备注","tags":["One","one","Two"],"group":"项目B"}""");
        Check(Row(edited).Tags.SequenceEqual(["One", "Two"]) && Row(edited, Second).Note == "新备注",
            "批量备注或标签编辑失败。");
        const string sealedValue = "mac1:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var privateEdit = JsonSerializer.Serialize(new { note = "新备注", sealedNotePassword = sealedValue });
        await Reject(manager.ExecuteAsync("edit", [first, second.Id], privateEdit), "不能向多个账号写入同一密码。");
        await Reject(manager.ExecuteAsync("edit", [second.Id], """{"note":"","sealedNotePassword":"unprotected"}"""),
            "密码字段必须是密文。");
        await manager.ExecuteAsync("edit", [second.Id], privateEdit);
        var exported = await manager.ExecuteAsync("export", [pending.Id, second.Id, second.Id]);
        NoSecrets(exported.ToString());
        var contents = exported.Content!;
        Check(!contents.Contains("fake-access") && !contents.Contains("fake-identity") &&
            !contents.Contains("fake-password") && !contents.Contains("demo-project") && !contents.Contains(sealedValue),
            "导出只应提供必要的刷新登录信息。");
        var rows = AntigravityExchange.Parse(contents);
        Check(rows.Length == 2 && rows.Single(row => row.Pending).Login.Email == Pending &&
            rows.Single(row => !row.Pending) is { Note: "新备注", Group: "项目B", Login.RefreshToken: "1/fake-refresh-import" },
            "导出应能重新导入，待授权记录应保持待授权。");
        network.Validate = input => Task.FromResult(input);
        network.Authorized = Login(Second);
        await Reject(manager.ExecuteAsync("authorize", [pending.Id]), "重新授权不能串号。");
        network.Authorized = Login(Pending);
        network.Refresh = _ => throw new InvalidOperationException("授权不应同步查询额度。");
        var result = await manager.ExecuteAsync("authorize", [pending.Id]);
        Check(result.RefreshIds?.SequenceEqual([pending.Id]) == true, "授权应后台刷新且不影响其他账号。");
        network.Refresh = login => Task.FromResult(Quota(login));
        var authorized = Row(result, Pending);
        Check(authorized.Id == pending.Id && !authorized.NeedsAuth, "完成授权应更新原条目。");
    }

    private static async Task CheckSwitch(AntigravityManager manager, FakeNetwork network, FakeDesktop desktop,
        Guid first, Guid second)
    {
        var attempts = desktop.Attempts;
        network.Validate = _ => Task.FromResult(Login(First));
        await Reject(manager.ExecuteAsync("switch", [second]), "校验身份不匹配时应阻止切换。");
        Check(desktop.Attempts == attempts, "身份校验失败时不应退出客户端。");
        network.Validate = _ => throw new AgException("授权已失效。", true);
        await Reject(manager.ExecuteAsync("switch", [second]), "无效登录不能切换。");
        Check(Row(await manager.ExecuteAsync("list"), Second).NeedsAuth, "失效账号应显示重新授权。");
        network.Authorized = Login(First);
        await Reject(manager.ExecuteAsync("authorizeSwitch", [second], "keep"),"授权选错账号时不可继续切换。");
        Check(desktop.Attempts == attempts, "授权选错账号不可写入桌面。");
        network.Authorized = Login(Second, "reauthorized");
        var updated = Row(await manager.ExecuteAsync("authorize", [second]), Second);
        Check(updated.Id == second && updated.Note == "新备注" && updated.SealedNotePassword != null && !updated.NeedsAuth,
            "重新授权应保留原备注与账号标识。");
        network.Validate = login => Task.FromResult(login);
        desktop.Failure = new AgException("请退出客户端后重试。");
        await Reject(manager.ExecuteAsync("switch", [second]), "桌面切号失败不应报告成功。");
        Check(Row(await manager.ExecuteAsync("list")).Current, "切换失败要保留原当前账号。");
        desktop.Failure = new AgException("请手动打开客户端。", updated: network.Authorized);
        var warning = await manager.ExecuteAsync("switch", [second]);
        Check(warning.Message!.Contains("手动") && warning.Accounts[0].Id == second &&
            warning.Accounts.Count(row => row.Current) == 1 && warning.Accounts[0].LastUsed > 0,
            "登录写入后若仅启动失败，应标记新账号并提示手动打开。");
        desktop.Failure = null;
        var beforeRetry = desktop.Attempts;
        var recovered = await manager.ExecuteAsync("authorizeSwitch", [second], "keep");
        Check(desktop.Attempts == beforeRetry + 1 && desktop.Kept == 1 && Row(recovered, Second).Current &&
            recovered.RefreshIds?.Single() == second, "授权成功只按原方式切换一次。");
        var beforeSync = desktop.Attempts;
        desktop.Observe = () => Login(First, "external");
        Check(Row(await manager.ExecuteAsync("syncActive")).Current && desktop.Attempts == beforeSync, "外部登录只同步当前标记");
        int probes = 0;
        desktop.Observe = () => ++probes == 1 ? network.Authorized : Login(First);
        Check(Row(await manager.ExecuteAsync("syncActive")).Current && probes == 2, "读取期间外部换号不能覆盖标记");
        desktop.Observe = () => Login("unknown@example.invalid","unknown");
        Check(Row(await manager.ExecuteAsync("syncActive")).Current, "未保存账号不匹配");
        desktop.Observe = () => network.Authorized with { Email = "" };
        Check(Row(await manager.ExecuteAsync("syncActive"),Second).Current, "没有邮箱也能唯一匹配已授权账号");
        desktop.Observe = () => Login(First, "external");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        network.Validate = async login => { started.SetResult(); await finish.Task.WaitAsync(Timeout); return login; };
        var switching = manager.ExecuteAsync("switch", [first]);
        await started.Task.WaitAsync(Timeout);
        try {
            Check(Row(await manager.ExecuteAsync("syncActive"),Second).Current,"内部切号进行中跳过外部同步");
            await Reject(manager.ExecuteAsync("switch", [second]), "不应同时启动两次切换。");
            await Reject(manager.ExecuteAsync("delete", [first]), "切换中的目标不能移入回收站。");
        } finally { finish.TrySetResult(); }
        Check((await switching.WaitAsync(Timeout)).Accounts[0].Id == first, "切换成功后当前账号应置顶。");
        network.Validate = login => Task.FromResult(login);
    }

    private static async Task CheckCancelledRotation(AntigravityManager manager, FakeNetwork network,
        FakeDesktop desktop, string root, Guid id)
    {
        foreach (var action in new[] { "refresh", "switch" }) {
            using var cancellation = new CancellationTokenSource();
            var before = Row(await manager.ExecuteAsync("list"));
            var attempts = desktop.Attempts;
            var rotated = Login(First, "cancelled-" + action) with { AccessToken = "", ExpiresAt = 0 };
            network.Validate = _ => { cancellation.Cancel(); throw new AgCancellationException(rotated, cancellation.Token); };
            network.Refresh = _ => { cancellation.Cancel(); throw new AgCancellationException(rotated, cancellation.Token); };
            var cancelled = false;
            try { await manager.ExecuteAsync(action, [id], ct: cancellation.Token).WaitAsync(Timeout); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "轮换令牌后取消仍应返回取消，不能变成操作失败。");
            var reloaded = new AntigravityManager(root, network, desktop);
            var after = Row(await reloaded.ExecuteAsync("list"));
            var saved = AntigravityExchange.Parse((await reloaded.ExecuteAsync("export", [id])).Content!)[0];
            Check(saved.Login.RefreshToken == rotated.RefreshToken && after.Error == before.Error &&
                after.NeedsAuth == before.NeedsAuth && after.Current == before.Current && desktop.Attempts == attempts,
                "取消必须保存已轮换令牌，不能新增错误提示或继续启动客户端。");
        }
        network.Validate = login => Task.FromResult(login);
        network.Refresh = login => Task.FromResult(Quota(login));
    }

    private static async Task CheckVerification(AntigravityManager manager, FakeNetwork network, FakeDesktop desktop, Guid id)
    {
        foreach (var unsafeLink in new[] { "file:///demo", "http://accounts.google.com", "https://google.com.example.invalid",
                     "https://google.com:8443", "https://example.invalid@accounts.google.com", "https://notgoogle.com" })
            Check(AntigravityManager.VerificationLink(unsafeLink, First) == null, "验证地址必须限制为 Google HTTPS。");
        network.Refresh = _ => throw new AgException("请完成 Google 验证。", requiresVerification: true,
            verificationUrl: "https://accounts.google.com/verify?authuser=0&login_hint=&state=test");
        var blocked = Row(await manager.ExecuteAsync("refresh", [id]));
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(blocked.VerificationUrl!).Query);
        Check(blocked.RequiresVerification && !blocked.NeedsAuth && query["authuser"] == First &&
            query["login_hint"] == First && query["Email"] == First && query["state"] == "test",
            "验证链接应指向所选邮箱并保留原有参数。");
        var count = desktop.Attempts;
        await Reject(manager.ExecuteAsync("switch", [id]), "待验证账号不能切换。");
        await Reject(manager.ExecuteAsync("authorizeSwitch",[id],"keep"), "网页验证不能由重新授权绕过。");
        Check(desktop.Attempts == count, "待验证账号不得写入桌面。");
        network.Refresh = _ => throw new AgException("网络暂不可用。");
        var offline = Row(await manager.ExecuteAsync("refresh", [id]));
        Check(offline.RequiresVerification && offline.VerificationUrl == blocked.VerificationUrl &&
            offline.Quotas.Length == 3, "网络故障应保留验证链接及上次额度。");
        network.Refresh = login => Task.FromResult(Quota(login));
        var ok = Row(await manager.ExecuteAsync("refresh", [id]));
        Check(!ok.RequiresVerification && ok.VerificationUrl == null && ok.Error == "",
            "验证完成刷新成功应清除提示。");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        network.Refresh = async login => {
            started.SetResult();
            await finish.Task.WaitAsync(Timeout);
            return Quota(Login(login.Email, "stale"));
        };
        var oldRefresh = manager.ExecuteAsync("refresh", [id]);
        await started.Task.WaitAsync(Timeout);
        try {
            network.Validate = _ => throw new AgException("请完成网页验证。", updated: Login(First, "challenge"),
                requiresVerification: true, verificationUrl: "https://accounts.google.com/verify");
            var imported = Row(await manager.ExecuteAsync("import", text: "1/fake-refresh-challenge").WaitAsync(Timeout));
            Check(imported.Id == id && imported.RequiresVerification && imported.VerificationUrl != null,
                "导入已核验邮箱但需要网页验证的账号时应保留可操作的提示。");
        } finally { finish.TrySetResult(); }
        Check(Row(await oldRefresh.WaitAsync(Timeout)).RequiresVerification,
            "旧登录的额度结果不能覆盖新登录的验证状态。");
        network.Validate = login => Task.FromResult(login);
        network.Refresh = login => Task.FromResult(Quota(login));
        await manager.ExecuteAsync("refresh", [id]);
    }

    private static async Task CheckDeletion(AntigravityManager manager, FakeNetwork network, Guid first, Guid second)
    {
        var before = AntigravityExchange.Parse((await manager.ExecuteAsync("export", [first])).Content).Single();
        await Reject(manager.ExecuteAsync("purge", [first]), "不可直接彻底删除正常账号。");
        var deleted = Row(await manager.ExecuteAsync("delete", [first]));
        Check(!deleted.Current && deleted.DeletedAt > 0, "当前账号移入回收站后应取消当前标记。");
        await Reject(manager.ExecuteAsync("export", [first]), "不应导出回收站内账号。");
        await Reject(manager.ExecuteAsync("delete", [second, first]), "混合正常与已删除账号时应拒绝整批操作。");
        var restored = await manager.ExecuteAsync("restore", [first]);
        Check(Row(restored, Second).DeletedAt == 0 && Row(restored).DeletedAt == 0 && Row(restored).Note == "新备注",
            "从回收站恢复不能丢失元数据，失败的批量删除不能部分生效。");
        await manager.ExecuteAsync("delete", [first]);
        var imported = Row(await manager.ExecuteAsync("import", text: First));
        var original = AntigravityExchange.Parse((await manager.ExecuteAsync("export", [first])).Content).Single();
        Check(imported.DeletedAt == 0 && imported.Id == first && !imported.NeedsAuth &&
            original.Login.RefreshToken == before.Login.RefreshToken,
            "重新导入回收站邮箱应恢复原账号及凭据。");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        network.Refresh = async login => {
            started.SetResult();
            await finish.Task.WaitAsync(Timeout);
            return Quota(login with { AccessToken = "late-response" });
        };
        var refreshing = manager.ExecuteAsync("refresh", [second]);
        await started.Task.WaitAsync(Timeout);
        try {
            await manager.ExecuteAsync("delete", [second]).WaitAsync(Timeout);
            await manager.ExecuteAsync("purge", [second]).WaitAsync(Timeout);
        } finally { finish.TrySetResult(); }
        Check((await refreshing.WaitAsync(Timeout)).Accounts.All(a => a.Id != second),
            "删除不应等待后台额度查询，迟到的结果不可恢复已删除账号。");
        network.Refresh = login => Task.FromResult(Quota(login));
    }

    private static async Task CheckDamagedStore(AntigravityManager manager, string file)
    {
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        var account = json[0]!["Account"]!;
        account["RequiresVerification"] = true;
        account["VerificationUrl"] = "https://example.invalid";
        File.WriteAllText(file, json.ToJsonString());
        Check((await manager.ExecuteAsync("list")).Accounts.All(a => a.VerificationUrl == null),
            "已保存的网页验证链接也应重新校验。");
        account["Current"] = true;
        json[1]!["Account"]!["Current"] = true;
        File.WriteAllText(file, json.ToJsonString());
        await Reject(manager.ExecuteAsync("list"), "一个账号库不应同时有多个当前账号。");
        json[1]!["Account"]!["Current"] = false;
        account["DeletedAt"] = 1;
        File.WriteAllText(file, json.ToJsonString());
        await Reject(manager.ExecuteAsync("list"), "回收站账号不能标记为当前账号。");
        account["Current"] = false;
        account["DeletedAt"] = 0;
        account["Name"] = null;
        var damaged = json.ToJsonString();
        File.WriteAllText(file, damaged);
        await Reject(manager.ExecuteAsync("list"), "损坏的账号元数据不应交给 UI。");
        Check(File.ReadAllText(file) == damaged, "读取失败必须保留原文件。");
    }
}
