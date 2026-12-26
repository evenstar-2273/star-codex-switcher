using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CodexAccountSwitcher.Core;

internal static class LiveTaskChecks
{
    internal sealed class Offline : IDesktopOperations
    {
        public Task CloseAsync(CancellationToken ct) => throw new InvalidOperationException("No real desktop in a synthetic runtime.");
        public Task OpenAsync(CancellationToken ct) => throw new InvalidOperationException("No real desktop in a synthetic runtime.");
    }

    private sealed class Tasks : ICodexTasks
    {
        public LiveTurn[]? Current = [];
        public int Reads;
        public bool Pending;
        public readonly List<Guid> Sent = [];
        public Task<LiveTurn[]?> SnapshotAsync(CancellationToken ct, bool requireConnected = false) { Reads++; return Task.FromResult(Current); }
        public Task<string> ResumeAsync(LiveTurn task, StopWindow stop, string account, string email, CancellationToken ct) {
            if (Pending) return Task.FromResult("pending");
            Sent.Add(task.ThreadId);
            if (Sent.Count == 2) throw new IOException("Reply lost");
            return Task.FromResult("started");
        }
    }
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var a = new LiveTurn(Guid.NewGuid(), Guid.NewGuid(), false, false);
        var b = new LiveTurn(Guid.NewGuid(), Guid.NewGuid(), false, false);
        var child = new LiveTurn(Guid.NewGuid(), Guid.NewGuid(), false, true);
        var waiting = a with { Turn = null, Waiting = true };
        var source = new Tasks();
        var from = Guid.NewGuid(); var to = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var stateWithQuota = AccountSnapshot.Empty with {
            ActiveAccountID = from, Settings = new(LiveTaskDetection: true, ResumeInterruptedTasks: true, AutoSwitchLowQuota: true),
            Accounts = [new(new(from, "A", null), "A", null, null), new(new(to, "B", null), "B", null, null)]
        };
        Usage? Fresh(Guid id) => new(90, now.AddDays(1), id == from ? 20 : 65, now.AddHours(1));
        var alt = Guid.NewGuid();
        var policy = SwitchPolicy.Default with { Short = 10, Week = 30, Overrides = [new(from,20,10)] };
        var choices = stateWithQuota with { Accounts = [..stateWithQuota.Accounts,
            new(new(alt,"C",null),"C",null,null,Subscription:new(now.AddDays(1),now),PlanType:"plus")] };
        Guid? Pick(SwitchPolicy p, Func<Guid,Usage?> usage) => QuotaSwitch.Select(choices with {
            Settings = choices.Settings with { SwitchPolicy = p } },usage,now)?.To;
        Usage? Mixed(Guid id) => id == from ? Fresh(id) : id == to ? Fresh(id)! with { PlanType="pro" } :
            new Usage(31, now.AddDays(1), 75, now.AddHours(1), 1, now.AddHours(1));
        Check(Pick(policy with { AccountIds = [from, alt] },Mixed) == alt &&
            Pick(policy with { AccountIds = [alt, to] },Mixed) == null &&
            Pick(policy with { AccountIds = [] },Mixed) == null, "Auto-switch scope restricts the current login and candidates");
        Check(QuotaSwitch.Select(stateWithQuota with { Settings = stateWithQuota.Settings with { ResumeInterruptedTasks = false } },
            Fresh,now)?.To == to, "Idle switching does not require automatic resume");
        Check(Pick(policy,Mixed) == to && Pick(policy with { Overrides = [] },Mixed) == null, "Account threshold overrides global, default compares margins");
        Check(Pick(policy with { Rules = ["remaining"] },Mixed) == alt &&
              Pick(policy with { Rules = ["plan","remaining"] },Mixed) == to &&
              Pick(policy with { Rules = ["expiry","plan"] },Mixed) == alt &&
              Pick(policy with { Rules = ["credit"] },Mixed) == alt &&
              Pick(policy with { Rules = ["credit"], WithoutCreditFirst = true },Mixed) == to, "Ordered criteria, unknown expiry and credit preference");
        Check(Pick(policy with { Short=101 },Mixed) == null && Pick(policy with { Rules=["expiry","expiry"] },Mixed) == null &&
            Pick(policy with { Overrides = [..policy.Overrides,new(to,65,0)] },Mixed) == alt, "Invalid rules and candidate threshold equality");
        Check(Pick(policy, id => id == from ? new Usage(10,now.AddDays(1),null,null) : Mixed(id)) == to, "Weekly-only threshold");
        Check(QuotaSwitch.Select(stateWithQuota, Fresh, now)?.To == to, "Exactly 20% triggers the opt-in switch.");
        Check(QuotaSwitch.Select(stateWithQuota with { ActiveIdentityConfirmed = false }, Fresh, now) == null &&
            QuotaSwitch.Select(stateWithQuota with { Settings = new() }, Fresh, now) == null &&
            QuotaSwitch.Select(stateWithQuota, id => id == from ? Fresh(id) : null, now) == null &&
            QuotaSwitch.Select(stateWithQuota, id => id == from ? Fresh(id) : new(0, now.AddDays(1), 95, now.AddHours(1)), now) == null &&
            QuotaSwitch.Select(stateWithQuota, Fresh, now.AddDays(2)) == null,
            "Unknown login, disabled option, stale data and exhausted candidates cannot trigger switching.");
        SwitchTaskGuard Guard(bool resume = true) => new(source, new(true, resume),
            TimeSpan.FromMilliseconds(8), TimeSpan.FromMilliseconds(2));
        var guard = Guard();
        Check(await guard.ConfirmAsync(null, false, ct) == "idle", "No loaded tasks can proceed immediately.");
        source.Current = [a];
        try { await guard.CheckAgainAsync(ct); throw new Exception("New activity during validation went unnoticed."); }
        catch (IOException) { }
        var idleOnly = new SwitchTaskGuard(source, new(true,false,true), automaticTarget:"B");
        Check(await idleOnly.ConfirmAsync(null,false,ct) == "deferred","Busy desktop waits for a later idle refresh");
        source.Current = [];
        Check(await idleOnly.ConfirmAsync(null,false,ct) == "idle","Idle handoff allowed without resume");
        source.Current = [a];
        try { await idleOnly.CheckAgainAsync(ct); throw new Exception("Idle switch interrupted a new turn"); }
        catch (IOException) { }
        var ticks = new List<int>();
        guard = Guard();
        source.Current = [a, child, b];
        Check(await guard.ConfirmAsync(p => {
            ticks.Add(p.Seconds!.Value);
            guard.Decide("switchCancel", "stale-choice");
        }, false, ct) == "countdown" && ticks.SequenceEqual(Enumerable.Range(1, 8).Reverse()), "Eight scoped countdown ticks.");
        await guard.CheckAgainAsync(ct);
        var message = await guard.ResumeAsync(new(100, 110), "test", "fixture@example.test", ct);
        Check(source.Sent.SequenceEqual([a.ThreadId, b.ThreadId]) && message.Contains("未确认结果"), "Only roots resume, lost reply is not retried.");
        await guard.ResumeAsync(new(100, 110), "test", "fixture@example.test", ct);
        Check(source.Sent.Count == 2, "A snapshot can be consumed only once.");
        var recovery = guard.Recovery!;
        Check(recovery.Rows is [{Status:"已续跑"}, {Status:"结果未确认",CanRetry:false}], "Unconfirmed request is never retryable");
        var probe = new Tasks { Pending = true };
        var batch = new SwitchRecovery(probe,[a,b],new(100,110),"test","fixture@example.test",
            TimeSpan.FromMilliseconds(4),TimeSpan.FromMilliseconds(150));
        await batch.RunAsync(null,progress => batch.Cancel(progress.Sessions![0].Id),ct);
        Check(batch.Rows is [{Status:"已取消",CanRetry:false},{CanRetry:true}] && probe.Sent.Count == 0,"Cancel one, time out the other");
        probe.Pending = false;
        await batch.RunAsync(batch.Rows[1].Id,null,ct);
        Check(probe.Sent.SequenceEqual([b.ThreadId]) && batch.Rows[1].Status == "已续跑","Retry just the selected timed out turn");
        try { await batch.RunAsync(batch.Rows[1].Id,null,ct); throw new Exception("Retried a completed turn."); } catch (IOException) { }
        source.Current = [a];
        guard = Guard();
        var cancel = await guard.ConfirmAsync(p => {
            if (p.Seconds == 7) guard.Decide("switchCancel", p.ChoiceId);
        }, false, ct);
        Check(cancel == "switchCancel" && !guard.NeedsResume, "Cancel during countdown.");
        guard = Guard();
        var waitSamples = 0;
        var result = await guard.ConfirmAsync(p => {
            if (p.Activity == "countdown") guard.Decide("switchWait", p.ChoiceId);
            if (p.Activity == "waiting") source.Current = ++waitSamples == 2 ? [b] : [];
        }, false, ct);
        Check(result == "idle" && waitSamples == 4, "Waiting for two consecutive idle samples includes new tasks.");
        await guard.CheckAgainAsync(ct);
        Check(!guard.NeedsResume, "Completed work is never resumed.");
        foreach (var state in new LiveTurn[]?[] { null, [waiting], [a, waiting] }) {
            guard = Guard();
            source.Current = state;
            result = await guard.ConfirmAsync(p => {
                if (p.Activity == "prompt") guard.Decide("switchCancel", p.ChoiceId);
            }, false, ct);
            Check(result == "switchCancel" && !guard.NeedsResume, "Approval/unknown state never starts a countdown.");
        }
        foreach (var state in new LiveTurn[]?[] { null, [waiting], [b], [a with { Turn = Guid.NewGuid() }] }) {
            guard = Guard();
            source.Current = [a];
            await guard.ConfirmAsync(_ => { }, false, ct);
            source.Current = state;
            try { await guard.CheckAgainAsync(ct); throw new Exception("Stale countdown used for changed tasks."); }
            catch (IOException) { }
        }
        source.Current = [a, b];
        guard = Guard();
        await guard.ConfirmAsync(_ => { }, false, ct);
        source.Current = [b];
        await guard.CheckAgainAsync(ct);
        await guard.ResumeAsync(new(100, 110), "test", "fixture@example.test", ct);
        Check(source.Sent.Count == 3 && source.Sent.Last() == b.ThreadId, "Recapture drops tasks completed during validation.");
        guard = Guard(false);
        await guard.ConfirmAsync(p => guard.Decide("switchNow", p.ChoiceId), false, ct);
        await guard.CheckAgainAsync(ct);
        Check(!guard.NeedsResume, "Opt-out prevents any continuation.");
        guard = Guard();
        await guard.ConfirmAsync(p => guard.Decide("switchNow", p.ChoiceId), true, ct);
        await guard.CheckAgainAsync(ct);
        Check(!guard.NeedsResume, "An ordinary restart cannot consume switch recovery.");
        Uri? Window(string url, string address) => CodexTaskChannel.LocalWindow(JsonSerializer.SerializeToElement(new {
            type = "page", url, webSocketDebuggerUrl = address
        }), 52341);
        const string local = "ws://127.0.0.1:52341/devtools/page/42";
        Check(Window("app://-/index.html", local) != null, "Accept the Codex desktop window.");
        Check(Window("https://example.test/index.html", local) == null && Window("app://-/index.html",
            local.Replace("52341", "52342")) == null && Window("app://-/index.html", local.Replace("127.0.0.1", "example.test")) == null,
            "Reject web content, a different port and non-loopback targets.");
#if !MACOS
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ICodexDesktop own = new DesktopController(_ => Task.FromResult(new DesktopInstallation(Environment.ProcessPath!)));
        Check(await own.InspectAsync(((IPEndPoint)listener.LocalEndpoint).Port, ct) == DesktopStatus.Connected,
            "A real test listener belongs to the exact fixture process.");
        Check(await own.InspectAsync(0, ct) == DesktopStatus.Unavailable, "No port is never treated as a connected desktop.");
#endif
        Console.WriteLine("PASS: live task checks, scoped countdown, wait, cancel, recapture, interruption guards and one-shot recovery.");
    }
}
