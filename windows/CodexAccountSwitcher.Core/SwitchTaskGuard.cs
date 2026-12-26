namespace CodexAccountSwitcher.Core;

// A decision and the captured turns belong to one handoff only. No session
// directory scan: a historical turn marker cannot prove a task is still live.
internal sealed class SwitchTaskGuard(ICodexTasks source, LiveTaskOptions options,
    TimeSpan? pollInterval = null, TimeSpan? second = null, string? automaticTarget = null)
{
    private sealed record Choice(string Id, TaskCompletionSource<string> Reply);
    private Choice? choice;
    private readonly TimeSpan poll = pollInterval ?? TimeSpan.FromSeconds(2);
    private readonly TimeSpan tick = second ?? TimeSpan.FromSeconds(1);
    private LiveTurn[]? observed;
    private LiveTurn[] candidates = [];
    private bool countdown;
    private bool immediate;
    private bool restart;
    internal bool NeedsResume => candidates.Length != 0;

    internal void Decide(string decision, string? id)
    {
        var current = Volatile.Read(ref choice);
        if (current != null && current.Id == id && decision is "switchCancel" or "switchWait" or "switchNow")
            current.Reply.TrySetResult(decision);
    }

    internal async Task<string> ConfirmAsync(Action<SwitchProgress>? report, bool restart, CancellationToken ct)
    {
        this.restart = restart;
        observed = await source.SnapshotAsync(ct, requireConnected: automaticTarget != null);
        if (automaticTarget != null && (observed == null || observed.Any(t => t.Waiting) ||
            observed is { Length: > 0 } && observed.All(t => t.Child) || !options.AutoSwitch || !options.Resume)) {
            report?.Invoke(new(0, "暂不自动切换。", Activity: "cancelled"));
            return "deferred";
        }
        if (observed is { Length: 0 }) return "idle";
        if (report == null) throw new IOException("无法确认 Codex 任务已完成，已停止操作。");
        var action = restart ? "重启" : "切换";
        var waiting = false;
        var canCount = !restart && options.Enabled && observed is { Length: > 0 } && observed.All(t => !t.Waiting);
        var hint = options.Resume && !restart && observed?.Any(t => !t.Waiting && !t.Child) == true
            ? "切号后仅续跑本次中断的主会话。可改为等待任务完成，或取消切换。"
            : "立即继续可能中断任务，本次不会自动续跑。";
        try {
            while (true) {
                var current = new Choice(Guid.NewGuid().ToString("N"), new(TaskCreationOptions.RunContinuationsAsynchronously));
                Volatile.Write(ref choice, current);
                var reply = current.Reply;
                if (waiting) {
                    var previousIdle = false;
                    while (!reply.Task.IsCompleted) {
                        report(new(8, observed == null ? "等待 Codex 退出或恢复实时连接…" : "正在等待 Codex 空闲…",
                            Activity: "waiting", ChoiceId: current.Id, Hint: "连续两次确认空闲后继续。等待期间可随时取消。"));
                        if (await Task.WhenAny(reply.Task, Task.Delay(poll, ct)) == reply.Task) break;
                        ct.ThrowIfCancellationRequested();
                        var latest = await source.SnapshotAsync(ct, requireConnected: automaticTarget != null);
                        if (reply.Task.IsCompleted) break;
                        if (automaticTarget != null && latest == null) {
                            report(new(0, "实时连接已断开，已取消自动切换。", Activity: "cancelled"));
                            return "deferred";
                        }
                        observed = latest;
                        if (observed is { Length: 0 } && previousIdle) { reply.TrySetResult("idle"); break; }
                        previousIdle = observed is { Length: 0 };
                    }
                } else if (canCount) {
                    for (var seconds = 8; seconds > 0; seconds--) {
                        var message = automaticTarget == null
                            ? $"检测到 {observed!.Length} 个运行中的任务，{seconds} 秒后切换账号。"
                            : $"额度已达阈值，{seconds} 秒后切换至 {automaticTarget}。";
                        report(new(8, message,
                            Activity: "countdown", ChoiceId: current.Id, Seconds: seconds, Hint: hint));
                        if (await Task.WhenAny(reply.Task, Task.Delay(tick, ct)) == reply.Task) break;
                        ct.ThrowIfCancellationRequested();
                    }
                    reply.TrySetResult("countdown");
                } else {
                    var message = observed == null
                        ? options.Enabled ? "未连接到 Codex，请先通过本工具重启 Codex 以启用实时检测。" : "Codex 正在运行，尚未开启实时任务检测。"
                        : observed.Any(t => t.Waiting) ? "有任务等待审批或输入，已暂停自动切换。" : $"Codex 有 {observed.Length} 个任务正在运行。";
                    report(new(8, message, Activity: "prompt", ChoiceId: current.Id, Hint: hint, Disconnected: observed == null));
                }
                var result = await reply.Task.WaitAsync(ct);
                if (result == "switchWait") { waiting = true; continue; }
                if (result == "switchCancel") report(new(0, "已取消" + action + "，Codex 仍保持当前状态。", Activity: "cancelled"));
                countdown = result == "countdown";
                immediate = result == "switchNow";
                return result;
            }
        } finally { Volatile.Write(ref choice, null); }
    }

    internal async Task CheckAgainAsync(CancellationToken ct)
    {
        candidates = [];
        if (immediate && (!options.Resume || restart || observed == null)) return;
        var current = await source.SnapshotAsync(ct, requireConnected: automaticTarget != null);
        if (automaticTarget != null && current == null)
            throw new IOException("Codex 实时连接已断开，已停止自动切换。");
        if (current is { Length: 0 }) return;
        if ((!immediate || automaticTarget != null) && (current == null || (!countdown && !immediate) ||
            current.Any(t => t.Waiting || observed?.Contains(t) != true)))
            throw new IOException("任务状态在切换前发生变化或无法确认，已保留当前登录。请重新确认后再试。");
        if (!restart && options.Resume && current != null)
            candidates = current.Where(t => !t.Waiting && !t.Child && t.Turn.HasValue && observed?.Contains(t) == true).Distinct().ToArray();
    }

    internal async Task<string> ResumeAsync(StopWindow stop, string account, string email, CancellationToken ct)
    {
        var pending = Interlocked.Exchange(ref candidates, []).ToList();
        var total = pending.Count;
        var started = 0;
        var uncertain = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        try {
            // Give Desktop's own restoration priority. Never replay a completed
            // operation or retry when the acknowledgement may have been lost.
            await Task.Delay(tick * 3, token);
            while (pending.Count > 0) {
                foreach (var task in pending.ToArray()) {
                    token.ThrowIfCancellationRequested();
                    string result;
                    try { result = await source.ResumeAsync(task, stop, account, email, token); }
                    catch { result = "uncertain"; }
                    if (result == "pending") continue;
                    pending.Remove(task);
                    if (result == "started") started++;
                    else if (result != "skipped") uncertain++;
                }
                if (pending.Count > 0) await Task.Delay(tick, token);
            }
        } catch (OperationCanceledException) { }
        var skipped = total - started - uncertain;
        return $"已续跑 {started} 个任务。" + (skipped > 0 ? $"有 {skipped} 个任务未满足续跑条件，已跳过。" : "") +
            (uncertain > 0 ? $"有 {uncertain} 个任务未确认结果，请在 Codex 查看，未重复发送。" : "");
    }
}
