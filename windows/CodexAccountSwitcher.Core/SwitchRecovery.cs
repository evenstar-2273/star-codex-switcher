namespace CodexAccountSwitcher.Core;

public sealed record ResumeRow(string Id, string Title, string Status, bool CanCancel, bool CanRetry);

// Scoped to one confirmed handoff. Only retry an operation known not to have
// sent turn/start. A lost acknowledgement must never cause a second message.
internal sealed class SwitchRecovery(ICodexTasks source, LiveTurn[] turns, StopWindow stop,
    string account, string email, TimeSpan tick, TimeSpan? timeout = null)
{
    private enum Phase { Waiting, Checking, Started, Skipped, Uncertain, Cancelled, TimedOut }
    private sealed class Item(LiveTurn turn)
    {
        internal readonly LiveTurn Turn = turn;
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal Phase State;
        internal ResumeRow Row()
        {
            var label = Turn.Name?.Replace('\r',' ').Replace('\n',' ').Trim();
            if (string.IsNullOrWhiteSpace(label)) label = "会话 " + Turn.ThreadId.ToString("N")[..8];
            return new(Id, label, State switch {
                Phase.Waiting => "等待就绪", Phase.Checking => "核对中", Phase.Started => "已续跑",
                Phase.Skipped => "已跳过", Phase.Cancelled => "已取消", Phase.TimedOut => "等待超时",
                _ => "结果未确认"
            }, State == Phase.Waiting, State == Phase.TimedOut);
        }
    }
    private readonly Item[] items = turns.Select(t => new Item(t)).ToArray();
    private readonly Lock gate = new();
    internal ResumeRow[] Rows { get { lock (gate) return items.Select(i => i.Row()).ToArray(); } }

    internal void Cancel(string? id)
    {
        lock (gate) {
            if (items.FirstOrDefault(i => i.Id == id) is { State: Phase.Waiting } item)
                item.State = Phase.Cancelled;
        }
    }

    internal async Task<string> RunAsync(string? retry, Action<SwitchProgress>? report, CancellationToken ct)
    {
        Item[] batch;
        lock (gate) {
            if (retry == null) batch = items;
            else if (items.FirstOrDefault(i => i.Id == retry) is { State: Phase.TimedOut } item) {
                item.State = Phase.Waiting;
                batch = [item];
            } else throw new IOException("此会话已处理，请在 Codex 中查看。");
        }
        void Progress() => report?.Invoke(new(95,"正在核对中断的会话…", Sessions:Rows));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        Progress();
        try {
            // Let the desktop restore sessions first. The user can also opt out per row.
            await Task.Delay(tick * (retry == null ? 3 : 1),token);
            while (true) {
                foreach (var item in batch) {
                    token.ThrowIfCancellationRequested();
                    lock (gate) {
                        if (item.State != Phase.Waiting) continue;
                        item.State = Phase.Checking;
                    }
                    Progress();
                    string result;
                    try { result = await source.ResumeAsync(item.Turn,stop,account,email,token); }
                    catch { result = "uncertain"; }
                    lock (gate) item.State = result switch {
                        "pending" => Phase.Waiting, "started" => Phase.Started, "skipped" => Phase.Skipped,
                        _ => Phase.Uncertain
                    };
                    Progress();
                }
                lock (gate) if (!batch.Any(i => i.State == Phase.Waiting)) break;
                await Task.Delay(tick,token);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        lock (gate) {
            foreach (var item in batch.Where(i => i.State == Phase.Waiting)) item.State = Phase.TimedOut;
            int Count(Phase status) => items.Count(i => i.State == status);
            var message = $"已续跑 {Count(Phase.Started)} 个任务。";
            if (Count(Phase.Skipped) > 0) message += $"已跳过 {Count(Phase.Skipped)} 个任务。";
            if (Count(Phase.Cancelled) > 0) message += $"已取消 {Count(Phase.Cancelled)} 个任务。";
            if (Count(Phase.TimedOut) > 0) message += "等待超时的会话可单独重试。";
            if (Count(Phase.Uncertain) > 0) message += "部分任务未确认结果，请在 Codex 查看，未重复发送。";
            return message;
        }
    }
}
