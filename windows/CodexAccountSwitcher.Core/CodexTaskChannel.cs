using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

internal enum DesktopStatus { Stopped, Unavailable, Connected }

internal interface ICodexDesktop : IDesktopOperations
{
    Task<DesktopStatus> InspectAsync(int port, CancellationToken ct);
    Task OpenAsync(int port, CancellationToken ct);
}

internal sealed record LiveTaskOptions(bool Enabled = false, bool Resume = false, bool AutoSwitch = false);
internal sealed record LiveTurn(Guid ThreadId, Guid? Turn, bool Waiting, bool Child, string? Name = null);
internal sealed record StopWindow(long Start, long End);
internal interface ICodexTasks
{
    Task<LiveTurn[]?> SnapshotAsync(CancellationToken ct, bool requireConnected = false);
    Task<string> ResumeAsync(LiveTurn task, StopWindow stop, string account, string email, CancellationToken ct);
}

// Only use the endpoint requested by this installation at launch. Never scan
// ports or start a second app-server (it cannot see Desktop's running tasks).
internal sealed class CodexTaskChannel : IDesktopOperations, ICodexTasks
{
    private readonly IDesktopOperations desktop;
    private readonly string endpointFile;
    private int port;
    internal LiveTaskOptions Options { get; set; } = new();
    internal StopWindow? Stop { get; private set; }
    internal string? LaunchNotice { get; private set; }

    internal CodexTaskChannel(IDesktopOperations desktop, string dataPath)
    {
        this.desktop = desktop;
        endpointFile = Path.Combine(dataPath, "codex-task-port.json");
        try {
            SecureFiles.RejectLinks(endpointFile);
            var saved = JsonSerializer.Deserialize<int>(File.ReadAllBytes(endpointFile));
            if (saved is >= 1024 and <= 65535) port = saved;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        Stop = null;
        var start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await desktop.CloseAsync(ct);
        Stop = new(start, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        port = 0;
    }

    public async Task OpenAsync(CancellationToken ct)
    {
        LaunchNotice = null;
        if (!Options.Enabled || desktop is not ICodexDesktop host) {
            await desktop.OpenAsync(ct);
            return;
        }
        using (var listener = new TcpListener(IPAddress.Loopback, 0)) {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        await host.OpenAsync(port, ct);
        try { SecureFiles.AtomicWrite(endpointFile, JsonSerializer.SerializeToUtf8Bytes(port)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LaunchNotice = "实时连接仅本次有效，重新打开切号工具后请重启 Codex。";
        }
    }

    public async Task<LiveTurn[]?> SnapshotAsync(CancellationToken ct, bool requireConnected = false)
    {
        if (desktop is not ICodexDesktop host) return requireConnected ? null : [];
        try {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            var state = await host.InspectAsync(Options.Enabled ? port : 0, limit.Token);
            if (state == DesktopStatus.Stopped) return requireConnected ? null : [];
            if (!Options.Enabled || port == 0 || state != DesktopStatus.Connected) return null;
            var reply = await EvaluateAsync(host, port, new { action = "snapshot", deadline = Deadline() }, limit.Token);
            if (reply.ValueKind != JsonValueKind.Array) return null;
            var tasks = reply.Deserialize<LiveTurn[]>(AccountSnapshot.JsonOptions);
            if (tasks == null || tasks.Any(t => t == null || t.ThreadId == Guid.Empty ||
                (!t.Waiting && (t.Turn == null || t.Turn == Guid.Empty))) ||
                tasks.Select(t => t.ThreadId).Distinct().Count() != tasks.Length) return null;
            return tasks;
        } catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    public async Task<string> ResumeAsync(LiveTurn task, StopWindow stop, string account, string email, CancellationToken ct)
    {
        if (desktop is not ICodexDesktop host || !Options.Enabled || !Options.Resume ||
            port == 0 || task.Waiting || task.Child || task.Turn == null) return "skipped";
        // Retry readiness checks only. Once a request that may have sent
        // turn/start loses its acknowledgement it must not be repeated.
        var dispatched = false;
        try {
            if (await host.InspectAsync(port, ct) != DesktopStatus.Connected) return "pending";
            var response = await EvaluateAsync(host, port, new {
                action = "resume", deadline = Deadline(), threadId = task.ThreadId, turn = task.Turn,
                start = stop.Start, end = stop.End, account, email
            }, ct, () => dispatched = true);
            return response.ValueKind switch {
                JsonValueKind.String => response.GetString()!,
                JsonValueKind.Null or JsonValueKind.Undefined => "pending",
                _ => "uncertain"
            };
        } catch (Exception) when (!dispatched && !ct.IsCancellationRequested) { return "pending"; }
    }

    internal async Task<RecoveryProbe?> QuotaAsync(QuotaWatch watch, bool send, CancellationToken ct)
    {
        if (desktop is not ICodexDesktop host || !Options.Enabled || port == 0 ||
            send && (watch.Observed == null || watch.Claimed != watch.Observed)) return null;
        try {
            if (await host.InspectAsync(port, ct) != DesktopStatus.Connected) return null;
            var reply = await EvaluateAsync(host,port,new {
                action = send ? "quotaResume" : "quotaCheck", deadline = Deadline(),
                threadId = watch.Thread, turn = watch.Observed, owner = watch.Owner, enabledAt = watch.EnabledAt,
                prompt = send ? watch.Prompt : null
            },ct);
            return reply.ValueKind == JsonValueKind.Object ? reply.Deserialize<RecoveryProbe>(AccountSnapshot.JsonOptions) : null;
        } catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private static long Deadline() => DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds();
    private static readonly Lazy<string> Script = new(() => {
        using var reader = new StreamReader(typeof(CodexTaskChannel).Assembly.GetManifestResourceStream("Star.CodexTasks.js")!);
        return reader.ReadToEnd();
    });
    private static readonly HttpClient Local = new(new SocketsHttpHandler {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.Zero
    }) { MaxResponseContentBufferSize = 1024 * 1024 };

    internal static Uri? LocalWindow(JsonElement page, int port)
    {
        if (!page.TryGetProperty("type", out var kind) || kind.GetString() is not ("page" or "webview") ||
            !page.TryGetProperty("url", out var url) || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var app) ||
            app.GetLeftPart(UriPartial.Path) != "app://-/index.html" ||
            !page.TryGetProperty("webSocketDebuggerUrl", out var endpoint) ||
            !Uri.TryCreate(endpoint.GetString(), UriKind.Absolute, out var socket) || socket.Scheme != "ws" ||
            socket.Host != "127.0.0.1" || socket.Port != port || socket.UserInfo != "" || socket.Query != "" || socket.Fragment != "" ||
            !socket.AbsolutePath.StartsWith("/devtools/page/", StringComparison.Ordinal)) return null;
        return socket;
    }

    private static async Task<JsonElement> EvaluateAsync(ICodexDesktop host, int port, object operation, CancellationToken ct,
        Action? willSend = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        using var pages = JsonDocument.Parse(await Local.GetByteArrayAsync($"http://127.0.0.1:{port}/json/list", token));
        var uri = pages.RootElement.EnumerateArray().Select(p => LocalWindow(p, port)).FirstOrDefault(u => u != null);
        if (uri == null) return default;
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        await socket.ConnectAsync(uri, token);
        if (await host.InspectAsync(port, token) != DesktopStatus.Connected) return default;
        var request = JsonSerializer.SerializeToUtf8Bytes(new {
            id = 1, method = "Runtime.evaluate", @params = new {
                expression = Script.Value + "\n(" + JsonSerializer.Serialize(operation) + ")",
                awaitPromise = true, returnByValue = true, silent = true, timeout = 5500
            }
        });
        token.ThrowIfCancellationRequested();
        willSend?.Invoke();
        await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, token);
        var data = new byte[256 * 1024];
        while (true) {
            var length = 0;
            while (true) {
                if (length == data.Length) throw new IOException("任务状态响应过大。");
                var part = await socket.ReceiveAsync(data.AsMemory(length), token);
                if (part.MessageType != WebSocketMessageType.Text) throw new IOException("实时连接已断开。");
                length += part.Count;
                if (part.EndOfMessage) break;
            }
            using var message = JsonDocument.Parse(data.AsMemory(0, length));
            if (!message.RootElement.TryGetProperty("id", out var id) || id.GetInt32() != 1) continue;
            var result = message.RootElement.GetProperty("result");
            if (result.TryGetProperty("exceptionDetails", out _)) throw new IOException("无法确认任务状态。");
            return result.GetProperty("result").GetProperty("value").Clone();
        }
    }
}
