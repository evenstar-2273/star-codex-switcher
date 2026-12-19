using System.Text.Json;
using CodexAccountSwitcher.Core;
using StarSwitcher.Mac;

internal static class AntigravityBridgeChecks
{
    internal static async Task RunAsync()
    {
        static void Require(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Antigravity 桥接检查失败。");
        }
        static JsonElement Request(string action, Guid[] ids, string? text = null) =>
            JsonSerializer.SerializeToElement(new { command = "antigravity", action, ids, text });

        Require(AgGoogleOAuth.Load().ClientId == AgGoogleOAuth.DefaultClientId);

        var id = Guid.NewGuid();
        var calls = 0;
        var installs = 0;
        var bridge = new AntigravityBridge(async (action, ids, text, ct) => {
            calls++;
            if (action == "installCli") {
                Require(ids.Length == 0 && text == null && ct.CanBeCanceled);
                if (++installs == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            if (action is "authorize" or "refresh" or "import" or "local") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            if (action == "edit") Require(ids.SequenceEqual([id]) && text == """{"note":"测试"}""");
            if (action == "cli") Require(ids.Length == 0 && text == "");
            return new AgResult([new AgAccount(id, "fixture@example.test", "", "PRO",
                [new AgQuota("Gemini", 52, 1800000000, "Weekly")], 1000, true, "测试",
                ["开发"], "工作", 0, "", false, 995)], CliAvailable: true);
        });

        var reply = await bridge.ExecuteAsync(Request("list", []));
        var json = JsonSerializer.SerializeToElement(reply, JsonSerializerOptions.Web);
        var row = json.GetProperty("accounts")[0];
        Require(row.GetProperty("id").GetGuid() == id && row.GetProperty("quotas")[0].GetProperty("window").GetString() == "Weekly");
        Require(!row.GetProperty("needsAuth").GetBoolean() && json.GetProperty("cliAvailable").GetBoolean());
        Require(!row.TryGetProperty("login", out _) && !row.TryGetProperty("refreshToken", out _));
        var savedBridge = new AntigravityBridge((action, ids, text, ct) =>
            Task.FromResult(reply! with { Message = "部分导入成功。", RefreshIds = [id] }));
        var saved = await savedBridge.ExecuteAsync(Request("import", [], "fixture@example.test"));
        var savedJson = JsonSerializer.SerializeToElement(saved, JsonSerializerOptions.Web);
        Require(savedJson.GetProperty("refreshIds")[0].GetGuid() == id);
        Require(savedJson.GetProperty("message").GetString() == "部分导入成功。");
        await savedBridge.StopAsync();
        // A missing optional quota CLI must not prevent authorizing, reauthorizing or importing.
        var timedOut = false;
        var freshBridge = new AntigravityBridge((action, ids, text, ct) => {
            if (action == "authorize" && !timedOut) {
                timedOut = true;
                throw new AgException("浏览器授权超时，请重新授权。");
            }
            Require((action is "authorize" or "local" or "import") && ct.CanBeCanceled);
            return Task.FromResult(reply! with { CliAvailable = false });
        });
        try { await freshBridge.ExecuteAsync(Request("authorize", [])); Require(false); }
        catch (AgException ex) { Require(ex.Message == "浏览器授权超时，请重新授权。"); }
        foreach (var request in new[] {
            Request("authorize", []), Request("authorize", [id]), Request("local", []), Request("import", [], "fixture@example.test")
        }) {
            var result = await freshBridge.ExecuteAsync(request);
            Require(result is { CliAvailable: false } && result.Accounts.Single().Id == id);
        }
        await freshBridge.StopAsync();
        await bridge.ExecuteAsync(Request("edit", [id, id], """{"note":"测试"}"""));
        await bridge.ExecuteAsync(Request("cli", [], ""));
        foreach (var invalid in new[] {
            Request("unknown", []), Request("export", []), Request("delete", []), Request("refresh", []),
            Request("installCli", [id]), Request("installCli", [], "custom path"),
            Request("purge", [Guid.Empty]), Request("switch", [id, Guid.NewGuid()]),
            Request("authorize", [id, Guid.NewGuid()]), Request("import", [], "  ")
        }) {
            try { await bridge.ExecuteAsync(invalid); Require(false); }
            catch (InvalidDataException) { }
        }
        Require(calls == 3);
        var install = JsonSerializer.SerializeToElement(new { command = "antigravity", action = "installCli" });
        foreach (var request in new[] {
            Request("authorize", [id]), Request("import", [], "fixture@example.test"), Request("local", []), install
        }) {
            var pending = bridge.ExecuteAsync(request);
            Require(!pending.IsCompleted);
            await bridge.ExecuteAsync(Request("cancel", []));
            try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); Require(false); }
            catch (OperationCanceledException) { }
        }
        var installed = await bridge.ExecuteAsync(install);
        Require(calls == 8 && installs == 2 && installed?.CliAvailable == true);
        var refreshing = bridge.ExecuteAsync(Request("refresh", [id]));
        await bridge.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        try { await refreshing; Require(false); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS: Antigravity scope, schema, metadata, simulated CLI install, cancellation and shutdown.");
    }
}
