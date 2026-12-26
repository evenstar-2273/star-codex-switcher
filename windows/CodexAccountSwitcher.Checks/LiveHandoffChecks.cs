using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;

// Real Swift host, isolated logins and a loopback desktop fixture. The JS
// methods themselves are exercised by CodexTasks.test.mjs.
internal sealed class LiveHandoffChecks : ICodexDesktop, ILoginValidator, IResetCreditService, ISubscriptionReader, IDisposable
{
    private readonly Guid thread = Guid.NewGuid(), turn = Guid.NewGuid();
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(60));
    private TcpListener? listener;
    private int captures, resumes, closes, quotaResumes;
    private bool rejectNewLogin;
    private string expected = "";
    private Exception? transportFailure;

    private static void Check(bool ok, string description) { if (!ok) throw new Exception(description); }
    public static async Task RunAsync(string host, string data, string home)
    {
        var fixture = new LiveHandoffChecks(); // GuardedAccountClient owns and disposes its validator.
        var token = fixture.lifetime.Token;
        var original = LoginCredential.Read(Path.Combine(home, "auth.json"));
        // Scope these synthetic grants to a verified renderer identity.
        var ownerClaims = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string,object> {
            ["https://api.openai.com/auth"] = new { chatgpt_account_id = original.AccountID, user_id = "test-owner" }
        });
        var access = "e30." + Convert.ToBase64String(ownerClaims).TrimEnd('=').Replace('+','-').Replace('/','_') + ".fixture";
        foreach (var path in Directory.GetFiles(Path.Combine(data,"accounts"),"auth.json",SearchOption.AllDirectories).Append(Path.Combine(home,"auth.json"))) {
            var record = LoginCredential.Read(path);
            if (record.AccountID != original.AccountID) continue;
            var json = System.Text.Json.Nodes.JsonNode.Parse(record.Bytes)!;
            json["tokens"]!["access_token"] = access;
            SecureFiles.AtomicWrite(path,JsonSerializer.SerializeToUtf8Bytes(json));
        }
        var port = fixture.Start(0);
        SecureFiles.AtomicWrite(Path.Combine(data, "codex-task-port.json"), JsonSerializer.SerializeToUtf8Bytes(port));
        await using var client = new GuardedAccountClient(host, data, home, fixture, fixture, fixture,
            (login, _) => Task.FromResult(new Usage(login.AccountID == original.AccountID ? 20 : 75,
                DateTimeOffset.UtcNow.AddDays(2), 92, DateTimeOffset.UtcNow.AddHours(1))), fixture);
        var plan = new TaskCompletionSource<(Guid Target, string Ticket)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticks = new List<int>();
        var progress = new List<SwitchProgress>();
        client.AutomaticSwitchRequested += (id, ticket) => plan.TrySetResult((id, ticket));
        client.SwitchProgressChanged += p => {
            progress.Add(p);
            if (p.Seconds.HasValue) ticks.Add(p.Seconds.Value);
            if (p.Activity == "prompt") _ = client.CommandAsync("switchCancel", language: p.ChoiceId);
            if (fixture.rejectNewLogin && p.Activity == "countdown") _ = client.CommandAsync("switchNow", language: p.ChoiceId);
        };
        await client.InitializeAsync();
        while (client.State.Accounts.Length < 2 || client.State.Accounts.Any(row => row.Usage == null))
            await Task.Delay(10, token);
        await client.CommandAsync("liveTaskDetection", value: true);
        var active = client.State.ActiveAccountID!.Value;
        await client.CommandAsync("liveThreads");
        Check(client.State.Settings.LiveThreads?.Single() == fixture.thread, "Live thread picker");
        await client.CommandAsync("quotaRecovery",active,language:JsonSerializer.Serialize(new { thread=fixture.thread, prompt="继续" }));
        while (client.State.Settings.Recovery?.Status.Contains("已发送") != true) await Task.Delay(25,token);
        await client.CommandAsync("refreshQuiet",active);
        await Task.Delay(1400,token);
        Check(fixture.quotaResumes == 1 && fixture.closes == 0, "Quota recovery must not switch or duplicate messages");
        await client.CommandAsync("quotaRecovery",active);
        Check(client.State.Settings.Recovery == null, "Disabling quota recovery removes the binding");
        var policy = SwitchPolicy.Default with { WhileRunning=true, Week=15, Overrides=[new(active,15,20)], Rules=["expiry","credit","remaining"] };
        await client.CommandAsync("switchPolicy",language:JsonSerializer.Serialize(policy));
        Check(client.State.Settings.SwitchPolicy?.Limits(active).Week == 20 && client.State.Settings.SwitchPolicy.Week == 15, "Rule persistence");
        await client.CommandAsync("resumeInterruptedTasks", value: true);
        await client.CommandAsync("autoSwitchLowQuota", value: true);
        await client.CommandAsync("refreshQuiet");
        var request = await plan.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        fixture.expected = LoginCredential.Read(Path.Combine(data, "accounts", request.Target.ToString().ToUpperInvariant(), "auth.json")).AccountID;
        await client.CommandAsync("switch", request.Target, language: request.Ticket).WaitAsync(token);
        if (fixture.transportFailure != null) throw fixture.transportFailure;
        Check(client.State.ActiveAccountID == request.Target && client.State.Error == null,
            "Automatic host switch failed: " + client.State.Error);
        Check(ticks.SequenceEqual(Enumerable.Range(1, 8).Reverse()) && fixture.captures >= 3 && fixture.resumes == 1 &&
            progress.Last().Percent == 100 && progress.Last().Notice?.Contains("已续跑 1") == true,
            $"Unexpected handoff: {ticks.Count} ticks, {fixture.captures} snapshots, {fixture.resumes} recoveries, {progress.Last().Notice}");
        var previous = File.ReadAllBytes(Path.Combine(home, "auth.json"));
        fixture.rejectNewLogin = true;
        await client.CommandAsync("switch", client.State.Accounts.First(a => a.Profile.Id != request.Target).Profile.Id).WaitAsync(token);
        Check(client.State.ActiveAccountID == request.Target && client.State.Error != null && fixture.resumes == 1 &&
            previous.SequenceEqual(File.ReadAllBytes(Path.Combine(home, "auth.json"))), "Rollback must not resume a turn under the wrong login.");
        Console.WriteLine("PASS: real host + isolated desktop WebSocket, 20% quota, 8-second countdown, successful one-shot recovery and rollback.");
    }

    public Task ValidateAsync(LoginCredential login, CancellationToken ct) {
        if (rejectNewLogin && closes >= 2) throw new IOException("Synthetic login rejected.");
        return Task.CompletedTask;
    }
    public Task<ResetCreditSnapshot> ReadAsync(LoginCredential login, CancellationToken ct) => Task.FromResult(new ResetCreditSnapshot(0, null));
    Task<SubscriptionLookup> ISubscriptionReader.ReadAsync(LoginCredential login, CancellationToken ct) =>
        Task.FromResult(new SubscriptionLookup(login.AccountID, null, null, "test"));
    public Task ConsumeAsync(LoginCredential login, string? id, CancellationToken ct) => throw new NotSupportedException();
    public Task<DesktopStatus> InspectAsync(int port, CancellationToken ct) =>
        Task.FromResult(listener?.LocalEndpoint is IPEndPoint local && port == local.Port ? DesktopStatus.Connected : DesktopStatus.Unavailable);
    public Task OpenAsync(CancellationToken ct) => throw new InvalidOperationException();
    public Task OpenAsync(int port, CancellationToken ct) { Start(port); return Task.CompletedTask; }
    public Task CloseAsync(CancellationToken ct) { closes++; listener?.Stop(); listener = null; return Task.CompletedTask; }
    public void Dispose() { lifetime.Cancel(); listener?.Stop(); lifetime.Dispose(); }

    private int Start(int port)
    {
        listener = new(IPAddress.Loopback, port);
        listener.Start();
        var actual = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = ListenAsync(listener, actual, lifetime.Token);
        return actual;
    }
    private async Task ListenAsync(TcpListener server, int port, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested) {
            TcpClient connection;
            try { connection = await server.AcceptTcpClientAsync(ct); }
            catch (Exception ex) when (ct.IsCancellationRequested || ex is ObjectDisposedException or SocketException) { return; }
            using var client = connection;
            try {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct);
                string? key = null;
                while (await reader.ReadLineAsync(ct) is { Length: > 0 } header) {
                    if (header.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)) key = header.Split(':')[1].Trim();
                }
                if (line?.StartsWith("GET /json/list ") == true) {
                    var body = JsonSerializer.Serialize(new[] { new { type = "page", url = "app://-/index.html",
                        webSocketDebuggerUrl = $"ws://127.0.0.1:{port}/devtools/page/local" } });
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), ct);
                    continue;
                }
                Check(line?.StartsWith("GET /devtools/page/local ") == true && key != null, "Invalid WebSocket target.");
                var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
                using var socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
                var payload = new byte[65536];
                var count = 0;
                while (true) {
                    var part = await socket.ReceiveAsync(payload.AsMemory(count), ct);
                    count += part.Count;
                    if (part.EndOfMessage) break;
                }
                using var request = JsonDocument.Parse(payload.AsMemory(0, count));
                var script = request.RootElement.GetProperty("params").GetProperty("expression").GetString()!;
                Check(script.Contains("thread/loaded/list") && script.Contains("turn/start") && !script.Contains("synthetic-"), "Unexpected desktop script.");
                using var args = JsonDocument.Parse(script[(script.LastIndexOf('\n') + 2)..^1]);
                var op = args.RootElement;
                object value;
                if (op.GetProperty("action").GetString() == "quotaCheck") {
                    value = new { status = op.GetProperty("turn").ValueKind == JsonValueKind.Null ? "observed" : "recovered", turn };
                } else if (op.GetProperty("action").GetString() == "quotaResume") {
                    Check(op.GetProperty("turn").GetGuid() == turn && op.GetProperty("threadId").GetGuid() == thread && op.GetProperty("prompt").GetString() == "继续", "Incorrect quota resume target");
                    quotaResumes++;
                    value = new { status = "started" };
                } else if (op.GetProperty("action").GetString() == "snapshot") {
                    captures++;
                    value = new[] { new { threadId = thread, turn, waiting = false, child = false } };
                } else {
                    Check(op.GetProperty("account").GetString() == expected && op.GetProperty("threadId").GetGuid() == thread &&
                        op.GetProperty("turn").GetGuid() == turn && op.GetProperty("end").GetInt64() >= op.GetProperty("start").GetInt64(),
                        "Recovery bound to wrong account or turn.");
                    resumes++;
                    value = "started";
                }
                var response = JsonSerializer.SerializeToUtf8Bytes(new { id = 1, result = new { result = new { value } } });
                await socket.SendAsync(response.AsMemory(), WebSocketMessageType.Text, true, ct);
            } catch (Exception ex) when (!ct.IsCancellationRequested) { transportFailure = ex; }
        }
    }
}
