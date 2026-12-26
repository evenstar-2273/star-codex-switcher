using System.Text.Json;

namespace CodexAccountSwitcher.Core;

internal sealed record QuotaWatch(Guid Account, Guid Thread, string Owner, string Prompt, long EnabledAt,
    Guid? Observed = null, Guid? Claimed = null, string? Result = null);
internal sealed record RecoveryProbe(string Status, Guid? Turn = null);

public sealed partial class GuardedAccountClient
{
    private string ConfigPath => Path.Combine(dataPath, "codex-switch-rules.json");
    private SwitchConfig switchConfig = new(SwitchPolicy.Default, [], []);
    private Guid[] liveThreads = [];
    private System.Threading.Timer? recoveryTimer;
    private Task? recoveryTask;
    private sealed record Selection(Guid Thread, string Prompt);
    private RecoverySelection? CurrentRecovery(Guid? id)
    {
        var watch = switchConfig.Watches.FirstOrDefault(w => w.Account == id);
        if (watch == null || !desktop.Options.Enabled) return null;
        return new(watch.Account, watch.Thread, watch.Prompt, watch.Result ??
            (watch.Observed == null ? "等待所选会话运行" : "已记录进行中的任务"));
    }

    private void ReadSwitchConfig()
    {
        try {
            SecureFiles.RejectLinks(ConfigPath);
            if (!File.Exists(ConfigPath)) return;
            var data = JsonSerializer.Deserialize<SwitchConfig>(File.ReadAllBytes(ConfigPath));
            if (data?.Policy?.Valid() != true || data.LastUsed == null || data.Watches == null ||
                data.Watches.Any(w => w == null || w.Account == Guid.Empty || w.Thread == Guid.Empty ||
                    w.Prompt is not { Length: > 0 and <= 500 } || w.Owner is not { Length: 64 } || w.EnabledAt <= 0) ||
                data.Watches.DistinctBy(w => w.Account).Count() != data.Watches.Length) throw new JsonException();
            switchConfig = desktop.Options.Enabled ? data : data with { Watches = [] };
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            desktop.Options = desktop.Options with { AutoSwitch = false };
            error = "切号规则无法读取，已停用自动切号和原账号续跑。请重新保存设置。";
        }
    }

    private void SaveConfig(SwitchConfig next)
    {
        SecureFiles.RejectLinks(ConfigPath);
        SecureFiles.AtomicWrite(ConfigPath,JsonSerializer.SerializeToUtf8Bytes(next));
        switchConfig = next;
    }
    private void ClearRecoveries()
    {
        if (switchConfig.Watches.Length != 0) SaveConfig(switchConfig with { Watches = [] });
    }
    private void UpdateSwitchHistory(Guid id, bool remove)
    {
        var data = switchConfig;
        var history = new Dictionary<Guid,long>(data.LastUsed);
        if (remove) {
            history.Remove(id);
            data = data with { Policy = data.Policy with { Overrides = data.Policy.Overrides.Where(v => v.Id != id).ToArray(),
                AccountIds = data.Policy.AccountIds?.Where(candidate => candidate != id).ToArray() },
                Watches = data.Watches.Where(w => w.Account != id).ToArray() };
        } else history[id] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try { SaveConfig(data with { LastUsed = history }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            switchConfig = data;
            error = "账号操作已完成，但本地切号偏好未能保存。";
        }
    }
    private string? ConfirmOwner(Guid id)
    {
        if (!desktop.Options.Enabled || !initialized || core?.State.ActiveAccountID != id || !core.State.ActiveIdentityConfirmed ||
            core.State.IsMutating || core.State.IsAddingAccount || !core.State.Accounts.Any(a => a.Profile.Id == id)) return null;
        var active = LoginCredential.Read(Path.Combine(activeHome, "auth.json"));
        var saved = LoginCredential.Read(CredentialPath(id));
        var owner = ProjectAccountState.Owner(active);
        return owner != null && owner == ProjectAccountState.Owner(saved) && CredentialRefreshPolicy.SameIdentity(active,saved) ? owner : null;
    }

    private async Task ConfigureSwitchAsync(string command, Guid? account, string? text)
    {
        try {
            if (command == "switchPolicy") {
                var policy = JsonSerializer.Deserialize<SwitchPolicy>(text ?? "", AccountSnapshot.JsonOptions);
                if (policy?.Valid() != true || policy.AccountIds?.Any(id => !State.Accounts.Any(a => a.Profile.Id == id)) == true ||
                    policy.Overrides.Any(o => !State.Accounts.Any(a => a.Profile.Id == o.Id)))
                    throw new IOException("请检查额度阈值、账号和优先顺序。");
                SaveConfig(switchConfig with { Policy = policy });
                cancelledSource = null; proposedSwitch = null;
                return;
            }
            if (command == "liveThreads") {
                liveThreads = [];
                var tasks = await desktop.SnapshotAsync(usageLifetime.Token, requireConnected:true) ??
                    throw new IOException("尚未连接 Codex，请开启实时检测并通过本工具重启 Codex。");
                liveThreads = tasks.Where(t => !t.Child && !t.Waiting && t.Turn != null).Select(t => t.ThreadId).ToArray();
                return;
            }
            if (account is not Guid id || core?.State.ActiveAccountID != id)
                throw new IOException("当前账号已改变，请重新选择会话。");
            var remaining = switchConfig.Watches.Where(w => w.Account != id).ToArray();
            if (string.IsNullOrWhiteSpace(text)) { SaveConfig(switchConfig with { Watches = remaining }); return; }
            var choice = JsonSerializer.Deserialize<Selection>(text,AccountSnapshot.JsonOptions);
            if (choice == null || choice.Thread == Guid.Empty || string.IsNullOrWhiteSpace(choice.Prompt) || choice.Prompt.Length > 500)
                throw new IOException("请选择会话并填写 1–500 字的继续指令。");
            var owner = ConfirmOwner(id) ?? throw new IOException("未确认当前账号和工作区，请重新检查登录。");
            var watch = new QuotaWatch(id, choice.Thread, owner, choice.Prompt.Trim(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var probe = await desktop.QuotaAsync(watch,false,usageLifetime.Token);
            if (probe?.Status is not ("observed" or "idle") || ConfirmOwner(id) != owner)
                throw new IOException("无法确认该本地主会话、当前登录或额度。请核对会话并确认 Codex 已连接。");
            SaveConfig(switchConfig with { Watches = [..remaining, watch with { Observed = probe.Turn }] });
            ScheduleRecovery();
        } catch (JsonException) { throw new IOException("请检查切号设置格式。"); }
    }

    // Observe active turns between quota refreshes. Never send from a historical
    // failure, after losing the owner, or while another switch owns the gate.
    private void ScheduleRecovery(int seconds = 1)
    {
        if (stopping || !desktop.Options.Enabled || switchConfig.Watches.Length == 0) return;
        lock (commandStateLock) {
            if (stopping) return;
            recoveryTimer ??= new(_ => context.Post(_ => {
                if (!stopping && recoveryTask?.IsCompleted != false) recoveryTask = RecoverQuotaAsync();
            }, null), null, Timeout.Infinite, Timeout.Infinite);
            recoveryTimer.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        }
    }
    private async Task RecoverQuotaAsync()
    {
        var delay = 15;
        try {
            var watch = switchConfig.Watches.FirstOrDefault(w => w.Account == core?.State.ActiveAccountID);
            if (watch == null || stopping || busy || activeCommand != null || ConfirmOwner(watch.Account) != watch.Owner) return;
            var ct = usageLifetime.Token;
            var generation = Volatile.Read(ref usageGeneration);
            var probe = await desktop.QuotaAsync(watch,false,ct);
            if (probe == null || stopping || generation != Volatile.Read(ref usageGeneration)) return;
            if (probe.Status == "waiting") delay = 60;
            if (probe.Status is not ("observed" or "recovered" or "waiting") || !commands.Wait(0)) return;
            try {
                if (stopping || busy || !switchConfig.Watches.Any(w => ReferenceEquals(w,watch)) ||
                    ConfirmOwner(watch.Account) != watch.Owner || generation != Volatile.Read(ref usageGeneration)) return;
                void Update(QuotaWatch replacement)
                {
                    SaveConfig(switchConfig with { Watches = switchConfig.Watches.Select(w => w.Account == watch.Account ? replacement : w).ToArray() });
                    Notify();
                }
                if (probe.Status == "observed" && probe.Turn is Guid turn && turn != Guid.Empty && turn != watch.Claimed && turn != watch.Observed)
                    Update(watch with { Observed = turn, Result = null });
                if (watch.Observed is not Guid failed || failed == watch.Claimed || probe.Turn != failed) return;
                if (probe.Status == "waiting" && watch.Result == null) Update(watch with { Result = "任务因额度用尽而停止，正在等待恢复" });
                if (probe.Status != "recovered" || proposedSwitch is { } proposal && DateTimeOffset.UtcNow - proposal.At < TimeSpan.FromSeconds(30)) return;
                // Make the claim durable before the only operation that can send.
                // A timeout or process exit must never cause a duplicate message.
                var claimed = watch with { Claimed = failed, Result = "续跑请求已登记，请核对会话" };
                Update(claimed);
                var result = await desktop.QuotaAsync(claimed,true,ct);
                Update(claimed with { Result = result?.Status switch {
                    "started" => "额度已恢复，已发送继续指令",
                    "skipped" => "会话、账号或额度发生变化，已跳过续跑",
                    _ => "续跑结果未确认，请核对会话，不会重复发送"
                } });
            } finally { commands.Release(); }
        } catch (Exception) { /* Fail closed on shutdown, locked stores and transient desktop failures. */ }
        finally { ScheduleRecovery(delay); }
    }
}
