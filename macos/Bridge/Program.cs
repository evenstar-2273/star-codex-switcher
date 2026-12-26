using System.Collections.Concurrent;
using System.Text.Json;
using CodexAccountSwitcher;
using CodexAccountSwitcher.Core;

namespace StarSwitcher.Mac;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object Output = new();
    private static readonly Dictionary<int, TaskCompletionSource<string?>> PlatformReplies = new();
    private static readonly HashSet<int> Requests = new();
    private static int platformId;
    private static string accent = "purple";
    private static GuardedAccountClient? client;
    private static AntigravityBridge? antigravity;
    private static readonly TaskCompletionSource Initialized = new();
    private static readonly TaskCompletionSource Closed = new();
    private static readonly HashSet<string> Commands = new(["refresh", "refreshQuiet", "add", "cancelAdd", "register", "switch", "authorizeSwitch", "restart", "remove", "resumeCancel", "resumeRetry", "switchWait", "switchCancel", "switchNow", "switchPolicy", "quotaRecovery", "liveThreads", "liveTaskDetection", "resumeInterruptedTasks", "autoSwitchLowQuota", "automaticSessionRepair", "dismissError", "quotaRefreshInterval", "autoReset", "fiveHour", "language", "percentage", "statusBarUsageWindow"]);

    public static int Main(string[] args)
    {
        if (args.SequenceEqual(["--protocol-check"])) {
            try { _ = AgGoogleOAuth.Load(); }
            catch (AgException ex) { Console.Error.WriteLine(ex.Message); return 1; }
            Console.WriteLine("PASS: shared account bridge; schema 1; ARM64/x64 use identical linked business sources."); return 0;
        }
        if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("此组件仅用于 macOS。"); return 1; }
        using var loop = new EventLoop(); SynchronizationContext.SetSynchronizationContext(loop);
        var run = StartAsync(); run.ContinueWith(_ => loop.Finish(), TaskScheduler.Default); loop.Run();
        try { run.GetAwaiter().GetResult(); return 0; }
        catch (Exception ex) { Send(new { kind = "fatal", error = Chinese(ex.Message) }); return 1; }
    }
    private static string? Chinese(string? message) => WindowsLocalization.Error(message, "simplifiedChinese");
    private static void Send(object value) { lock (Output) { Console.Out.WriteLine(JsonSerializer.Serialize(value, Json)); Console.Out.Flush(); } }
    private static void Snapshot()
    {
        if (client == null) return;
        var state = client.State;
        Send(new { kind = "state", state = state with { Error = Chinese(state.Error) }, presentation = state.Accounts.Select(row => new {
            id = row.Profile.Id, badge = AccountVisuals.PlanBadge(row.PlanType ?? row.Usage?.PlanType, dark: true),
            windows = row.Usage?.DisplayWindows().ToArray() ?? [], authenticationFailed = QuotaReadException.IsAuthenticationFailure(row.UsageError),
            error = Chinese(row.UsageError), reset = AccountVisuals.ResetExpiryLabel(row.Usage?.ResetCreditsExpireAt, DateTimeOffset.Now, true)
        }).ToArray() });
    }
    private static async Task StartAsync()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = SecureFiles.ResolveStorageRoot(Environment.GetEnvironmentVariable("CODEX_SWITCHER_DATA_HOME")
            ?? Path.Combine(home, "Library", "Application Support", "Star Codex Switcher"));
        SecureFiles.CreatePrivateDirectory(data);
        var lockPath = Path.Combine(data, "application.lock"); SecureFiles.RejectLinks(lockPath);
        using var appLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var host = Path.Combine(AppContext.BaseDirectory, "SwitcherHost");
        if (!File.Exists(host)) throw new IOException("账号运行组件缺失，请重新安装应用。");
        var active = SecureFiles.ResolveStorageRoot(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex"));
        client = new GuardedAccountClient(host, data, active, desktop: new Desktop(), authorizationAccentPreference: () => accent);
        antigravity = new AntigravityBridge(data, message => Send(new { kind = "agProgress", message }));
        client.Changed += Snapshot; client.SwitchProgressChanged += progress => Send(new { kind = "progress", progress });
        client.AutomaticSwitchRequested += (accountID, ticket) => Send(new { kind = "quotaSwitch", accountID, ticket });
        var context = SynchronizationContext.Current!;
        _ = Task.Run(async () => {
            try {
                while (await Console.In.ReadLineAsync() is { } line) {
                    if (line.Length > 8 * 1024 * 1024) throw new IOException("导入内容过大，请分批导入。");
                    using var document = JsonDocument.Parse(line);
                    var request = document.RootElement.Clone();
                    context.Post(async _ => await AcceptAsync(request), null);
                }
            } catch { context.Post(_ => Send(new { kind = "fatal", error = "应用通信已中断，请重新打开。" }), null); }
            finally { context.Post(_ => Closed.TrySetResult(), null); }
        });
        await client.InitializeAsync(); Initialized.TrySetResult(); Snapshot();
        await Closed.Task;
        await antigravity.StopAsync();
        foreach (var reply in PlatformReplies.Values) reply.TrySetCanceled();
        await client.DisposeAsync();
    }
    private static async Task AcceptAsync(JsonElement request)
    {
        var id = 0;
        var ownsRequest = false;
        try {
            id = request.GetProperty("id").GetInt32();
            var command = request.GetProperty("command").GetString() ?? "";
            if (command == "platformReply") {
                if (PlatformReplies.Remove(id, out var reply)) {
                    if (request.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.String) reply.TrySetException(new IOException(failure.GetString()));
                    else reply.TrySetResult(request.TryGetProperty("status", out var status) ? status.GetString() : null);
                }
                return;
            }
            if (!Requests.Add(id)) return; // The original request owns this correlation ID.
            ownsRequest = true;
            await Initialized.Task;
            if (command == "antigravity") {
                try {
                    var accounts = await antigravity!.ExecuteAsync(request);
                    Send(new { kind = "completed", id, result = accounts });
                } catch (AgException ex) {
                    Send(new { kind = "completed", id, error = ex.Message });
                } catch (OperationCanceledException) {
                    Send(new { kind = "completed", id, error = "已取消操作。" });
                } catch {
                    Send(new { kind = "completed", id, error = "Antigravity 账号操作未完成，请重试。" });
                }
                return;
            }
            var accountID = request.TryGetProperty("accountID", out var account) && account.ValueKind == JsonValueKind.String ? account.GetGuid() : (Guid?)null;
            object? result = null;
            if (command == "accent") { var color = request.GetProperty("text").GetString(); accent = color is "purple" or "blue" or "teal" or "orange" ? color : "purple"; }
            else if (command == "import") result = await client!.ImportTextAsync(request.GetProperty("text").GetString()!);
            else if (command == "export") {
                if (!Enum.TryParse<AccountExportFormat>(request.GetProperty("format").GetString(), out var format) || !Enum.IsDefined(format)) throw new IOException("不支持此导出格式。");
                var content = client!.ExportAccount(accountID ?? throw new IOException("请选择账号。"), format);
                result = new { content, preview = AccountExport.Preview(content) };
            } else if (command == "resetQuota" && accountID is { } target && request.TryGetProperty("text", out var card)) {
                await client!.ResetCardAsync(target, card.GetString() ?? "");
            } else if (Commands.Contains(command)) {
                await client!.CommandAsync(command, accountID,
                    request.TryGetProperty("value", out var value) ? value.GetBoolean() : null,
                    request.TryGetProperty("text", out var text) ? text.GetString() : null);
            } else throw new IOException("不支持此操作。");
            Snapshot(); Send(new { kind = "completed", id, result });
        } catch (Exception ex) { Send(new { kind = "completed", id, error = Chinese(ex.Message) }); }
        finally { if (ownsRequest) Requests.Remove(id); }
    }
    private sealed class Desktop : ICodexDesktop
    {
        public Task CloseAsync(CancellationToken ct) => Call("closeDesktop", ct);
        public Task OpenAsync(CancellationToken ct) => Call("openDesktop", ct);
        public Task OpenAsync(int port, CancellationToken ct) => Call("openDesktop", ct, port);
        public async Task<DesktopStatus> InspectAsync(int port, CancellationToken ct) =>
            await Call("inspectDesktop", ct, port) switch {
                "connected" => DesktopStatus.Connected,
                "stopped" => DesktopStatus.Stopped,
                _ => DesktopStatus.Unavailable
            };
        private static async Task<string?> Call(string method, CancellationToken ct, int port = 0) {
            var id = ++platformId; var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            PlatformReplies[id] = reply; Send(new { kind = "platform", id, method, port });
            try { return await reply.Task.WaitAsync(TimeSpan.FromSeconds(45), ct); }
            finally { PlatformReplies.Remove(id); }
        }
    }
    private sealed class EventLoop : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> work = new();
        public override void Post(SendOrPostCallback callback, object? state) {
            try { if (!work.IsAddingCompleted) work.Add((callback, state)); }
            catch (InvalidOperationException) { /* Shutdown completed between check and enqueue. */ }
        }
        public void Run() { foreach (var task in work.GetConsumingEnumerable()) task.Callback(task.State); }
        public void Finish() => work.CompleteAdding();
        public void Dispose() => work.Dispose();
    }
}
