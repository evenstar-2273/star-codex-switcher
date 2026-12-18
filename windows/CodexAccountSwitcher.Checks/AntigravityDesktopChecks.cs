using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;

internal static class AntigravityDesktopChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Reject(Func<Task> action, string message)
    {
        try { await action(); }
        catch (AgException e) {
            Check(!e.Message.Contains("example.invalid") && !e.Message.Contains("fixture-secret"),
                "登录错误中不应包含凭据。");
            return;
        }
        throw new InvalidOperationException(message);
    }

    private sealed class TestHost : IAgDesktopHost
    {
        public readonly List<string> Events = [];
        public Action<byte[]>? OnPublish;
        public bool FileLoginOnly { get; set; }
        public string? Failure;
        public void Prepare(string directory, int payloadSize) => Step("prepare");
        public Task CloseAsync(CancellationToken cancellationToken) { Step("close"); return Task.CompletedTask; }
        public void Publish(byte[] payload) { OnPublish?.Invoke(payload); Step("publish"); }
        public Task OpenAsync(CancellationToken cancellationToken) { Step("open"); return Task.CompletedTask; }
        private void Step(string action)
        {
            Events.Add(action);
            if (Failure == action) throw new AgException("模拟操作失败");
        }
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ag-desktop-").FullName;
        try {
            var directory = Path.Combine(root, ".gemini");
            var file = Path.Combine(directory, "jetski-standalone-oauth-token");
            var host = new TestHost();
            var desktop = new AntigravityDesktop(root, host);
            var credential = new AgCredential("test@example.invalid", "access", "fixture-secret",
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600, IdToken: "identity");
            await Reject(() => desktop.ReadLocalAsync(default), "无登录文件时应明确提示用户。");
            Check(!Directory.Exists(directory), "读取不能创建桌面配置。");
            await Reject(() => desktop.SwitchAsync(credential with { ExpiresAt = 1 }, default),
                "不可切换到过期账号。");
            using (var canceled = new CancellationTokenSource()) {
                canceled.Cancel();
                try { await desktop.SwitchAsync(credential, canceled.Token); }
                catch (OperationCanceledException) { }
            }
            Check(host.Events.Count == 0, "取消操作或校验失败时不能关闭客户端。");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(file, new byte[65537]);
            await Reject(() => desktop.ReadLocalAsync(default), "超出限制的登录文件应拒绝读取。");
            await Reject(() => desktop.SwitchAsync(credential, default), "不应覆盖异常的本地文件。");
            Check(host.Events.Count == 0 && new FileInfo(file).Length == 65537,
                "文件校验失败时不可关闭客户端或覆盖原文件。");
            File.WriteAllText(file, "prior");

            host.OnPublish = data => Check(File.ReadAllBytes(file).SequenceEqual(data),
                "桌面文件和系统登录必须一致。");
            await desktop.SwitchAsync(credential, default);
            Check(host.Events.SequenceEqual(["prepare", "close", "publish", "open"]), "启动和写入顺序错误。");
            Check(await desktop.ReadLocalAsync(default) == (credential with { Email = "" }),
                "桌面登录文件应可重新解析，由网络层校验邮箱。");
            using (var json = JsonDocument.Parse(File.ReadAllBytes(file))) {
                var payload = json.RootElement;
                var token = payload.GetProperty("token");
                Check(payload.GetProperty("auth_method").GetString() == "consumer" &&
                    token.GetProperty("token_type").GetString() == "Bearer" &&
                    token.GetProperty("expiry").GetString()!.EndsWith(".000000Z"),
                    "桌面登录格式必须与客户端一致。");
            }
            var cli = AntigravityDesktop.SerializeCredential(credential, forCli: true);
            Check(AntigravityDesktop.ParseCredential(cli) == credential, "CLI 登录需保留邮箱提示和 ID 信息。");
            var partial = AntigravityDesktop.ParseCredential("""{"token":{"refresh_token":"fixture-secret"}}"""u8.ToArray());
            Check(partial.Email == "" && partial.AccessToken == "" && partial.ExpiresAt == 0,
                "仅有刷新凭据时也可交由服务校验。");
#if !MACOS
            var executable = Path.Combine(root, "Antigravity test", "Antigravity.exe");
            var desktopStart = AntigravityDesktopHost.LaunchInfo(executable, root, false);
            var isolatedStart = AntigravityDesktopHost.LaunchInfo(executable, root, true);
            Check(desktopStart.FileName == executable && desktopStart.WorkingDirectory == Path.GetDirectoryName(executable) &&
                desktopStart.ArgumentList.SequenceEqual(["--reuse-window"]) && !desktopStart.UseShellExecute,
                "默认桌面启动应使用程序目录和原窗口参数。");
            Check(!desktopStart.Environment.ContainsKey("AGY_CLI_FORCE_FILE_TOKEN_STORAGE") &&
                isolatedStart.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] == "1" &&
                isolatedStart.Environment["USERPROFILE"] == root && !isolatedStart.Environment.ContainsKey("JETSKI_OAUTH_TOKEN") &&
                !isolatedStart.Environment.ContainsKey("GEMINI_HOME") && !isolatedStart.Environment.ContainsKey("ANTIGRAVITY_USER_DATA_DIR"),
                "独立登录只在本次启动中生效，不得从启动器继承其他登录位置。");
            Check(!AntigravityDesktopHost.RequiresFileLogin(directory, 2560) &&
                AntigravityDesktopHost.RequiresFileLogin(directory, 2561), "Windows 登录大小临界值判断错误。");
            var unified = Path.Combine(directory, "antigravity-unified-session");
            File.WriteAllText(unified, "marker");
            Check(AntigravityDesktopHost.RequiresFileLogin(directory, 256) && File.ReadAllText(unified) == "marker",
                "统一登录启用时不能覆盖默认系统登录。");
            var marker = Encoding.ASCII.GetBytes(new string('x', 65531) + "AGY_CLI_FORCE_FILE_TOKEN_STORAGE");
            Check(AntigravityDesktopHost.SupportsFileStorage(new MemoryStream(marker)) &&
                !AntigravityDesktopHost.SupportsFileStorage(new MemoryStream("unrelated"u8.ToArray())),
                "跨块标志也应识别，仅使用支持独立登录的版本。");
            var closed = new List<(int, nint)>();
            void Close(int pid, nint handle) => closed.Add((pid, handle));
            AntigravityDesktopHost.RequestSingleClose([], Close);
            foreach (var pid in new[] { 31, 45 }) {
                try {
                    AntigravityDesktopHost.RequestSingleClose([(31, 10), (pid, 20)], Close);
                    throw new InvalidOperationException("不能关闭多个进程或同一进程下的多个窗口。");
                } catch (AgException ex) { Check(ex.Message.Contains("多个"), "应提示保存工作后退出多窗口。"); }
            }
            Check(closed.Count == 0, "出现多个窗口时不得提前关闭任何一个。");
            AntigravityDesktopHost.RequestSingleClose([(31, 10)], Close);
            Check(closed.Count == 1 && closed[0] == (31, 10), "只应请求目标窗口正常退出。");
#else
            var app = "/Applications/Antigravity.app";
            var desktopStart = AntigravityDesktopHost.LaunchInfo(app, root, false);
            Check(desktopStart.FileName == "/usr/bin/open" && desktopStart.ArgumentList.SequenceEqual(["-n", "-a", app]),
                "macOS 应通过系统启动完整的应用包。");
#endif
            var project = Path.Combine(directory, "project.json");
            File.WriteAllText(project, "preserve");
            foreach (var failure in new[] { "prepare", "close", "publish" }) {
                host.Failure = failure;
                host.Events.Clear();
                await Reject(() => desktop.SwitchAsync(credential with { AccessToken = "second" }, default),
                    "切换失败不能报告成功。");
                Check(!host.Events.Contains("open") && (await desktop.ReadLocalAsync(default)).AccessToken == "access",
                    "切换失败需要保留原登录。");
            }
            host.OnPublish = _ => File.WriteAllText(file, "updated by client");
            await Reject(() => desktop.SwitchAsync(credential, default), "并发修改未处理。");
            Check(File.ReadAllText(file) == "updated by client", "失败还原不得覆盖客户端并发更新。");
            await Reject(() => desktop.ReadLocalAsync(default), "无效 JSON 应显示中文错误。");

            host.OnPublish = null;
            host.Failure = "open";
            try {
                await desktop.SwitchAsync(credential, default);
                throw new InvalidOperationException("启动失败不能报告成功。");
            } catch (AgException ex) {
                Check(ex.Updated == credential && ex.Message.Contains("手动打开"), "应说明已写入但需要手动启动。");
            }
            host.FileLoginOnly = true;
            Check(desktop.FileLoginOnly, "文件登录模式应反馈给账号管理器。");
            var other = credential with { AccessToken = "other" };
            try {
                await desktop.SwitchAsync(other, default);
                throw new InvalidOperationException("独立登录启动失败不能报告成功。");
            } catch (AgException ex) {
                Check(ex.Updated == null && ex.Message.Contains("切换器"), "文件登录失败不能要求手动启动或置为当前账号。");
            }
            Check((await desktop.ReadLocalAsync(default)).AccessToken == credential.AccessToken,
                "独立登录启动失败应恢复原文件。");
            var emptyHome = Path.Combine(root, "new-home");
            var firstLogin = new AntigravityDesktop(emptyHome, host);
            await Reject(() => firstLogin.SwitchAsync(other, default), "首次登录启动失败不能成功。");
            Check(!File.Exists(Path.Combine(emptyHome, ".gemini", "jetski-standalone-oauth-token")),
                "独立登录首次启动失败不能遗留新账号文件。");
            host.Failure = null;
            await desktop.SwitchAsync(other, default);
            Check((await desktop.ReadLocalAsync(default)).AccessToken == other.AccessToken,
                "独立登录启动成功应保留所选账号。");
#if !MACOS
            Check(File.ReadAllText(unified) == "marker", "切换不应改变统一登录标识。");
#endif
            Check(File.ReadAllText(project) == "preserve" && Directory.EnumerateFileSystemEntries(directory)
                    .All(path => path == file || path == project || Path.GetFileName(path) == "antigravity-unified-session"),
                "不应修改项目文件、其他客户端登录或遗留临时文件。");
            Console.WriteLine("Antigravity 桌面登录文件、启动顺序与失败还原检查通过。");
        } finally {
            SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root);
        }
    }
}
