using System.Text;
using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;

internal static class AntigravityWindowsCredentialChecks
{
    private const string PriorUnified = """{"token":{"refresh_token":"before","expires_in":1,"client_extra":42},"id_token":"old-id","client":true}""";
    private const string Before = "old-desktop-login";
    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private sealed class StoreHost : IAgDesktopHost
    {
        public bool FileLoginOnly => false;
        public string Directory = "", Email = "";
        public readonly Dictionary<string, byte[]> Slots = new();
        public readonly List<string> Written = [];
        public int Closed, Opened;
        public string? Failure;
        private bool unified;
        public byte[]? Read(string name) => Slots.TryGetValue(name, out var value) ? value.ToArray() : null;
        public void Write(string name, byte[] value) {
            Written.Add(name);
            if (name == AntigravityWindowsCredential.Legacy && Failure is "legacy" or "concurrent") {
                if (Failure == "concurrent") {
                    Slots[AntigravityWindowsCredential.Unified] = Bytes("newer-unified-login");
                    File.WriteAllText(Path.Combine(Directory, "antigravity-cli", "antigravity-oauth-token"), "newer-cli-login");
                }
                throw new AgException("模拟 Windows 凭据写入失败。");
            }
            if (name != AntigravityWindowsCredential.Unified || Failure != "stale") Slots[name] = value.ToArray();
        }
        public void Prepare(string directory, byte[] payload, string email) {
            Directory = directory; Email = email;
            unified = AntigravityWindowsCredential.Preflight(directory, payload, email, Read);
        }
        public byte[]? ReadLocal(string directory) => AntigravityWindowsCredential.ReadDesktop(directory, Read);
        public Task CloseAsync(CancellationToken ct) { Closed++; return Task.CompletedTask; }
        public void Publish(byte[] payload) => AntigravityWindowsCredential.Publish(Directory, payload, Email, unified, Read, Write);
        public Task OpenAsync(CancellationToken ct) { Opened++; return Task.CompletedTask; }
    }

    internal static async Task RunAsync()
    {
        foreach (var mode in new[] { "legacy", "unified", "legacy-failure", "unified-failure", "concurrent", "stale" }) {
            var root = System.IO.Directory.CreateTempSubdirectory("ag-system-store-").FullName;
            try {
                var host = new StoreHost();
                var dir = Path.Combine(root, ".gemini");
                var cli = Path.Combine(dir, "antigravity-cli", "antigravity-oauth-token");
                var fallback = Path.Combine(dir, "jetski-standalone-oauth-token");
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(cli)!);
                File.WriteAllText(fallback, Before); File.WriteAllText(cli, "old-cli-login");
                File.WriteAllText(Path.Combine(dir, "projects.json"), "project-and-session-fixture");
                var unified = !mode.StartsWith("legacy", StringComparison.Ordinal);
                if (unified) File.WriteAllText(Path.Combine(dir, "antigravity-unified-session"), "marker");
                host.Slots[AntigravityWindowsCredential.Unified] = Bytes(PriorUnified);
                host.Slots[AntigravityWindowsCredential.Legacy] = Bytes(Before);
                host.Failure = mode.EndsWith("failure", StringComparison.Ordinal) ? "legacy" : mode is "concurrent" or "stale" ? mode : null;
                var credential = new AgCredential("demo@example.invalid", "new-access", "new-refresh",
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600);
                var desktop = new AntigravityDesktop(root, host);
                var failed = false;
                try { await desktop.SwitchAsync(credential, default); }
                catch (AgException) { failed = true; }
                var success = mode is "legacy" or "unified";
                Check(failed != success && host.Closed == 1 && host.Opened == (success ? 1 : 0),
                    "切号成功才启动，凭据提交失败不得报告成功。");
                if (success) {
                    var expected = AntigravityDesktop.SerializeCredential(credential);
                    Check(File.ReadAllBytes(cli).SequenceEqual(expected) && File.ReadAllBytes(fallback).SequenceEqual(expected) &&
                        host.Slots[AntigravityWindowsCredential.Legacy].SequenceEqual(expected), "桌面文件、已初始化 CLI 与原生凭据必须一致。");
                    if (unified) {
                        var current = JsonNode.Parse(host.Slots[AntigravityWindowsCredential.Unified])!;
                        Check(current["client"]!.GetValue<bool>() && current["token"]!["client_extra"]!.GetValue<int>() == 42 &&
                            current["token"]!["expires_in"]!.GetValue<long>() > 3500 && current["id_token"] == null &&
                            current["id_token_email"]!.GetValue<string>() == credential.Email &&
                            current["token"]!["refresh_token"]!.GetValue<string>() == credential.RefreshToken,
                            "统一登录应保留客户端字段、更新邮箱和有效期，并清除旧账号 ID token。");
                    } else Check(Encoding.UTF8.GetString(host.Slots[AntigravityWindowsCredential.Unified]) == PriorUnified,
                        "旧桌面模式不能修改统一槽。");
                } else {
                    Check(File.ReadAllText(fallback) == Before && Encoding.UTF8.GetString(host.Slots[AntigravityWindowsCredential.Legacy]) == Before,
                        "提交失败必须恢复桌面文件并保留旧原生凭据。");
                    Check(File.ReadAllText(cli) == (mode == "concurrent" ? "newer-cli-login" : "old-cli-login") &&
                        Encoding.UTF8.GetString(host.Slots[AntigravityWindowsCredential.Unified]) == (mode == "concurrent" ? "newer-unified-login" : PriorUnified),
                        "回滚应恢复原登录，且不能覆盖并发写入的新登录。");
                }
                Check(File.ReadAllText(Path.Combine(dir, "projects.json")) == "project-and-session-fixture", "切号不能修改项目和会话记录。");
            } finally { SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root); }
        }
        await CheckPreflight();
        Console.WriteLine("Antigravity Windows 统一登录、旧槽与 CLI 同步、回读核验及失败回滚检查通过（合成凭据）。");
    }

    private static async Task CheckPreflight()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("ag-preflight-").FullName;
        try {
            var dir = Path.Combine(root, ".gemini");
            System.IO.Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "antigravity-unified-session"), "marker");
            var path = Path.Combine(dir, "jetski-standalone-oauth-token");
            File.WriteAllText(path, Before);
            foreach (var invalid in new string?[] { null, "not-json", "{}", "{\"token\":{},\"auth_method\":12}", "{\"token\":{},\"auth_method\":null}",
                "{\"token\":{},\"auth_method\":\"enterprise\"}", "{\"token\":{},\"extra\":\"" + new string('x', 2560) + "\"}" }) {
                var host = new StoreHost();
                if (invalid != null) host.Slots[AntigravityWindowsCredential.Unified] = Bytes(invalid);
                var credential = new AgCredential("demo@example.invalid", "new-access", "new-refresh", DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600);
                var failed = false;
                try { await new AntigravityDesktop(root, host).SwitchAsync(credential, default); }
                catch (AgException) { failed = true; }
                Check(failed && host.Closed == 0 && host.Written.Count == 0 && File.ReadAllText(path) == Before,
                    "统一槽缺失、格式不合法或容量超限必须在关闭客户端前拒绝，保留原文件。");
            }
            var valid = new StoreHost();
            valid.Slots[AntigravityWindowsCredential.Unified] = Bytes(PriorUnified);
            var changed = AntigravityDesktop.SerializeCredential(new AgCredential("demo@example.invalid", "new", "new", DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600, IdToken: "new-id"));
            var merged = JsonNode.Parse(AntigravityWindowsCredential.Merge(Bytes(PriorUnified), changed, "demo@example.invalid"))!;
            Check(merged["id_token"]!.GetValue<string>() == "new-id", "新授权 ID token 应更新到统一槽。");
            valid.Slots[AntigravityWindowsCredential.Unified] = changed.ToArray();
            valid.Slots[AntigravityWindowsCredential.Legacy] = AntigravityDesktop.SerializeCredential(new AgCredential("old@example.invalid", "old-access", "old-refresh", 3600));
            Check((await new AntigravityDesktop(root, valid).ReadLocalAsync(default)).RefreshToken == "new",
                "统一登录模式必须从统一槽导入当前账号，不能选择旧槽或旧文件。");
            valid.Slots.Remove(AntigravityWindowsCredential.Unified);
            var importRefused = false;
            try { await new AntigravityDesktop(root, valid).ReadLocalAsync(default); }
            catch (AgException) { importRefused = true; }
            Check(importRefused, "统一槽已退出时不能改用旧桌面文件导入。");
            valid.Slots[AntigravityWindowsCredential.Unified] = Bytes(PriorUnified);
            var initial = AntigravityWindowsCredential.Preflight(dir, changed, "demo@example.invalid", valid.Read);
            File.Delete(Path.Combine(dir, "antigravity-unified-session"));
            Check((await new AntigravityDesktop(root, valid).ReadLocalAsync(default)).RefreshToken == "old-refresh",
                "无统一标识时应优先读取普通系统槽。");
            var refused = false;
            try { AntigravityWindowsCredential.Publish(dir, changed, "demo@example.invalid", initial, valid.Read, valid.Write); }
            catch (AgException) { refused = true; }
            Check(refused && valid.Written.Count == 0, "预检后登录模式改变应拒绝提交。");
            // A fresh desktop without a unified marker must not require a preexisting native entry or CLI folder.
            var fresh = new StoreHost();
            Check(!AntigravityWindowsCredential.Preflight(dir, changed, "demo@example.invalid", fresh.Read), "首次登录默认走普通凭据槽。");
            AntigravityWindowsCredential.Publish(dir, changed, "demo@example.invalid", false, fresh.Read, fresh.Write);
            Check(fresh.Slots.ContainsKey(AntigravityWindowsCredential.Legacy) && !System.IO.Directory.Exists(Path.Combine(dir, "antigravity-cli")),
                "首次切换可创建普通凭据槽，不应强制创建或安装 CLI。");
        } finally { SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root); }
    }
}
