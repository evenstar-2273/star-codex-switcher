namespace CodexAccountSwitcher.Core;

// Retain the signed-in-account UI/core protocol, wrap desktop handoff
// with online validation and recovery, and stop the host around file import.
public interface IResetCardClient
{
    Task ResetCardAsync(Guid accountId, string cardId);
}

public sealed partial class GuardedAccountClient : IAccountClient, IResetCardClient, IAccountImporter, IAccountExporter, IAsyncDisposable, IDesktopOperations, ISwitchProgressSource
{
    private readonly string dataPath, activeHome;
    private readonly Func<IAccountRuntime> runtimeFactory;
    private readonly IResetCreditService resetCredits;
    private readonly bool ownsResetCredits;
    private readonly Func<LoginCredential, CancellationToken, Task<Usage>> usageReader;
    private readonly ISubscriptionReader subscriptionReader;
    private readonly bool ownsSubscriptionReader;
    private AccountSnapshot pausedState = AccountSnapshot.Empty;
    private bool initialized;
    private readonly CodexTaskChannel desktop;
    private readonly ILoginValidator validator;
    private readonly SemaphoreSlim commands = new(1);
    private readonly object commandStateLock = new();
    private volatile string? activeCommand;
    private readonly SemaphoreSlim loginCancellation = new(1);
    private TimeSpan loginCancellationTimeout = TimeSpan.FromSeconds(8);
    private IAccountRuntime? core;
    private GuardedSwitch? transaction;
    private volatile SwitchTaskGuard? taskGuard;
    private SwitchRecovery? lastRecovery;
    private Guid? recoveryAccount;
    public event Action<Guid, string>? AutomaticSwitchRequested;
    private QuotaSwitch? proposedSwitch;
    private Guid? cancelledSource;
    private int checkingQuotaSwitch;
    private bool automaticSessionRepair = true;
    private string RepairPreference => Path.Combine(dataPath, "automatic-session-repair.json");
    private string TaskPreference => Path.Combine(dataPath, "codex-live-tasks.json");
    private bool busy;
    private int foregroundWaiting;
    private volatile bool cancellingLogin;
    private volatile bool stopping;
    private string? error;
    private readonly bool directUsageEnabled;
    private readonly CancellationTokenSource usageLifetime = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (Usage? Usage, string? Error, DateTimeOffset At, bool UnknownCredits, string? ReportedPlan)> directUsage = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> usageRevisions = new();
    private Task? automaticUsageTask;
    private CancellationTokenSource? automaticUsageCancellation;
    private volatile bool initialCycleMayReset;
    private readonly SynchronizationContext context = SynchronizationContext.Current ?? new SynchronizationContext();
    private int usageGeneration;
    private readonly object usageStateLock = new();
    private readonly SemaphoreSlim usageReads = new(4);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> accountReads = new();
    private readonly Dictionary<Guid, Task> manualReads = new();
    private readonly Dictionary<Guid, CancellationTokenSource> manualReadCancellation = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> planHints = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> credentialFingerprints = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> resetNeedsRefresh = new();
    private sealed record SubscriptionEntry(SubscriptionSnapshot? Snapshot, string? PlanType, string Status, string? Error, DateTimeOffset At, string? Identity = null) {
        public bool ConfirmedFree => Status == "verified" && Snapshot == null && PlanType == "free";
    }
    private static string SubscriptionIdentity(LoginCredential credential) => credential.AccountID + "|" + credential.OrganizationID;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SubscriptionEntry> subscriptions = new();
    public AccountSnapshot State {
        get {
            var state = initialized && core != null ? core.State : pausedState;
            return state with {
                Settings = state.Settings with { AutomaticSessionRepair = automaticSessionRepair,
                    LiveTaskDetection = desktop.Options.Enabled, ResumeInterruptedTasks = desktop.Options.Resume,
                    AutoSwitchLowQuota = desktop.Options.AutoSwitch, SwitchPolicy = switchConfig.Policy,
                    Recovery = CurrentRecovery(state.ActiveAccountID), LiveThreads = liveThreads },
                IsMutating = busy || Volatile.Read(ref foregroundWaiting) != 0 || cancellingLogin || state.IsMutating, Error = error ?? state.Error,
                IsAddingAccount = state.IsAddingAccount || activeCommand == "add",
                Accounts = state.Accounts.Select(row => {
                    var current = directUsage.TryGetValue(row.Profile.Id, out var entry)
                        ? row with { Usage = entry.Usage ?? row.Usage, UsageError = entry.Error, UsageStatus = entry.Usage != null ? "loaded" : row.Usage != null ? row.UsageStatus : "unavailable" }
                        : row;
                    if ((entry.UnknownCredits || resetNeedsRefresh.ContainsKey(row.Profile.Id)) && current.Usage is { } knownUsage) current = current with { Usage = knownUsage with { ResetCreditsRemaining = null, ResetCreditsExpireAt = null, ResetCards = null } };
                    var hasSubscription = subscriptions.TryGetValue(row.Profile.Id, out var subscription);
                    var status = subscription?.Status ?? (directUsageEnabled ? "checking" : "unverified");
                    var snapshot = subscription?.Snapshot;
                    if (subscription?.ConfirmedFree != true && (!hasSubscription || status == "checking" && snapshot == null))
                        snapshot = row.Subscription?.ActiveUntil > DateTimeOffset.UtcNow ? row.Subscription with { IsVerified = false } : null;
                    if (status != "verified" && snapshot?.ActiveUntil <= DateTimeOffset.UtcNow) snapshot = null;
                    var actualExpiry = status == "verified" && snapshot?.IsVerified == true ? snapshot.ActiveUntil : (DateTimeOffset?)null;
                    return current with {
                        Subscription = snapshot, SubscriptionStatus = status, SubscriptionError = subscription?.Error,
                        PlanType = subscription?.ConfirmedFree == true ? "free" : SubscriptionPlan.Resolve(subscription?.Status == "verified" ? subscription.PlanType : null, entry.ReportedPlan ?? entry.Usage?.PlanType,
                            subscription?.PlanType ?? planHints.GetValueOrDefault(row.Profile.Id) ?? current.Usage?.PlanType ?? row.PlanType, actualExpiry)
                            ?? (entry.Usage?.Windows is { Length: > 0 } ? "free" : null)
                    };
                }).ToArray()
            };
        }
    }
    public event Action? Changed;
    public event Action<SwitchProgress>? SwitchProgressChanged;
    private void ReportSwitch(SwitchProgress value) => SwitchProgressChanged?.Invoke(value);
    private void Notify() {
        DetectChangedCredentials();
        // An initial Swift cycle may spend a reset credit. Remember that even
        // if auto reset is disabled again before the cycle finishes, so its
        // completion still invalidates an earlier, pre-consumption fast read.
        if (!initialCycleMayReset && core is { } runtime && runtime.State.UsageRefreshRevision <= 1 && runtime.State.Settings.AutoResetEnabled) {
            initialCycleMayReset = true;
            foreach (var receipt in usageRevisions) if (receipt.Value == 1) usageRevisions.TryUpdate(receipt.Key, 0, 1);
        }
        Changed?.Invoke();
        if (!directUsageEnabled || usageLifetime.IsCancellationRequested || busy || Volatile.Read(ref foregroundWaiting) != 0 || cancellingLogin || activeCommand == "add" || core == null || !initialized || core.State.IsMutating || core.State.IsAddingAccount) return;
        // The host owns the only periodic clock. A fresh revision, rather than
        // a second cache-age timer, means its configured interval is respected.
        // Startup reads also cover the first host cycle, which can finish later.
        TaskCompletionSource completion;
        lock (commandStateLock) {
            if (stopping || cancellingLogin || Volatile.Read(ref foregroundWaiting) != 0 || !commands.Wait(0)) return;
            activeCommand = "automaticQuotaRefresh";
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            automaticUsageTask = completion.Task;
            automaticUsageCancellation = CancellationTokenSource.CreateLinkedTokenSource(usageLifetime.Token);
        }
        var handedOff = false;
        try {
            if (usageLifetime.IsCancellationRequested || cancellingLogin || core == null || !initialized || core.State.IsMutating || core.State.IsAddingAccount) return;
            var hostRevision = core.State.UsageRefreshRevision;
            var revision = Math.Max(initialCycleMayReset ? 0 : 1, hostRevision);
            var ids = core.State.Accounts.Select(row => row.Profile.Id).Where(id => !resetNeedsRefresh.ContainsKey(id) &&
                (!directUsage.ContainsKey(id) || !usageRevisions.TryGetValue(id, out var consumed) || consumed < revision)).ToArray();
            if (ids.Length == 0) return;
            handedOff = true;
            _ = ReadAutomaticUsageAsync(ids, revision, Volatile.Read(ref usageGeneration), completion, automaticUsageCancellation.Token, initialFastRead: hostRevision == 0);
        } finally { if (!handedOff) CompleteAutomaticCommand(completion); }
    }
    private async Task ReadAutomaticUsageAsync(Guid[] ids, long revision, int generation, TaskCompletionSource completion, CancellationToken ct, bool initialFastRead) {
        var started = DateTimeOffset.UtcNow;
        try {
            await Task.WhenAll(ids.Select(id => ReadRevisionAsync(id, revision, generation, initialFastRead: initialFastRead, quiet: true, cancellation: ct)));
        }
        finally {
            CompleteAutomaticCommand(completion);
            if (!usageLifetime.IsCancellationRequested) context.Post(state => {
                Notify();
                if (!ct.IsCancellationRequested) { _ = OfferQuotaSwitchAsync(started, generation); ScheduleRecovery(); }
            }, null);
        }
    }
    private async Task OfferQuotaSwitchAsync(DateTimeOffset started, int generation)
    {
        if (!desktop.Options.AutoSwitch || AutomaticSwitchRequested == null || stopping || busy ||
            generation != Volatile.Read(ref usageGeneration) || Interlocked.Exchange(ref checkingQuotaSwitch, 1) != 0) return;
        try {
            Usage? Fresh(Guid id) => directUsage.TryGetValue(id, out var entry) && entry.At >= started &&
                entry.Error == null && !resetNeedsRefresh.ContainsKey(id) ? entry.Usage : null;
            var state = State;
            if (cancelledSource.HasValue && (cancelledSource != state.ActiveAccountID ||
                QuotaSwitch.Margin(cancelledSource.Value, Fresh(cancelledSource.Value), DateTimeOffset.UtcNow, switchConfig.Policy) > 0))
                cancelledSource = null;
            if (cancelledSource.HasValue || QuotaSwitch.Select(state, Fresh, DateTimeOffset.UtcNow, switchConfig.LastUsed) is not { } plan) return;
            var tasks = await desktop.SnapshotAsync(usageLifetime.Token, requireConnected: true);
            if (tasks == null || tasks.Any(t => t.Waiting) || tasks.Length > 0 && !switchConfig.Policy.WhileRunning || stopping || busy ||
                generation != Volatile.Read(ref usageGeneration) || !desktop.Options.AutoSwitch || state.Settings.SwitchPolicy != switchConfig.Policy || State.ActiveAccountID != plan.From) return;
            proposedSwitch = plan;
            AutomaticSwitchRequested?.Invoke(plan.To, plan.Ticket);
        } catch (Exception) { /* A failed background probe must leave the active login unchanged. */ }
        finally { Volatile.Write(ref checkingQuotaSwitch, 0); }
    }

    private async Task ValidateQuotaSwitchAsync(QuotaSwitch plan, CancellationToken ct)
    {
        const string changed = "账号或额度状态发生变化，已停止自动切换。";
        if (!desktop.Options.AutoSwitch || core?.State.ActiveAccountID != plan.From ||
            !switchConfig.Policy.Includes(plan.From) || !switchConfig.Policy.Includes(plan.To)) throw new IOException(changed);
        var from = LoginCredential.Read(CredentialPath(plan.From));
        var to = LoginCredential.Read(CredentialPath(plan.To));
        var live = LoginCredential.Read(Path.Combine(activeHome, "auth.json"));
        if (!CredentialRefreshPolicy.SameIdentity(live, from) ||
            !string.Equals(live.Email, from.Email, StringComparison.OrdinalIgnoreCase) ||
            CredentialRefreshPolicy.SameIdentity(live, to)) throw new IOException(changed);
        // The user may have waited for a long-running task. Check both
        // accounts again before asking Desktop for the final live snapshot.
        var values = await Task.WhenAll(usageReader(from, ct), usageReader(to, ct));
        var now = DateTimeOffset.UtcNow;
        if (QuotaSwitch.Margin(plan.From, values[0], now, switchConfig.Policy) is not <= 0 ||
            QuotaSwitch.Margin(plan.To, values[1], now, switchConfig.Policy) is not > 0) throw new IOException(changed);
    }
    private void CompleteAutomaticCommand(TaskCompletionSource completion) {
        lock (commandStateLock) { automaticUsageCancellation?.Dispose(); automaticUsageCancellation = null; activeCommand = null; commands.Release(); }
        completion.TrySetResult();
    }
    private async Task ReadRevisionAsync(Guid id, long revision, int generation, bool reconcileReset = false, bool initialFastRead = false, bool quiet = false, CancellationToken? cancellation = null) {
        await RefreshDirectUsageAsync(id, generation, reconcileReset: reconcileReset, quiet: quiet, cancellation: cancellation);
        // Failed reads count too: duplicate snapshots must not form a retry loop.
        lock (usageStateLock) { if (generation == usageGeneration) usageRevisions[id] = initialFastRead && initialCycleMayReset ? 0 : revision; }
    }
    private async Task<string?> RefreshDirectUsageAsync(Guid id, int generation, bool afterReset = false, bool reconcileReset = false, bool quiet = false, CancellationToken? cancellation = null) {
        var ct = cancellation ?? usageLifetime.Token;
        var entered = false; var accountEntered = false;
        var accountRead = accountReads.GetOrAdd(id, _ => new(1));
        Task? subscriptionTask = null;
        try {
            await accountRead.WaitAsync(ct); accountEntered = true;
            await usageReads.WaitAsync(ct); entered = true;
            if (generation != Volatile.Read(ref usageGeneration)) return null;
            var path = CredentialPath(id);
            var credential = LoginCredential.Read(path);
            lock (usageStateLock) {
                if (generation != usageGeneration) return null;
                credentialFingerprints[id] = Fingerprint(credential.Bytes);
                if (credential.PlanType != null) planHints[id] = credential.PlanType;
                else planHints.TryRemove(id, out _);
            }
            // The token's optional plan is local metadata: show it before either network request.
            if (!quiet) context.Post(_ => { if (!usageLifetime.IsCancellationRequested) Changed?.Invoke(); }, null);
            subscriptionTask = RefreshSubscriptionAsync(id, credential, generation, force: reconcileReset, quiet: quiet, ct);
            string? reportedPlan = null;
            Usage? fresh = null; string? failure = null; var creditsConfirmed = false;
            try { fresh = await usageReader(credential, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (QuotaReadException ex) {
                failure = ex.Message; reportedPlan = ex.PlanType;
                if (QuotaReadException.IsAuthenticationFailure(failure) && failure != QuotaReadException.AuthorizationRevoked && CredentialRefreshPolicy.Owns(Path.Combine(activeHome, "auth.json"), credential))
                    failure = CredentialRefreshPolicy.Deferred;
            }
            catch { failure = "读取额度失败，请检查网络后重试。"; }
            reportedPlan ??= fresh != null ? fresh.PlanType : directUsage.GetValueOrDefault(id).ReportedPlan;
            fresh ??= directUsage.GetValueOrDefault(id).Usage ?? State.Accounts.FirstOrDefault(row => row.Profile.Id == id)?.Usage;
            try {
                var credits = await resetCredits.ReadAsync(credential, ct);
                creditsConfirmed = credits.AvailableCount.HasValue;
                fresh ??= State.Accounts.FirstOrDefault(row => row.Profile.Id == id)?.Usage;
                if (fresh != null) fresh = fresh with { ResetCreditsRemaining = credits.AvailableCount ?? fresh.ResetCreditsRemaining, ResetCreditsExpireAt = credits.EarliestExpiry, ResetCards = credits.Credits, PendingCardId = credits.PendingCardId };
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { failure ??= "额度已读取，但重置次数明细暂时不可用。"; }
            lock (usageStateLock) {
                if (generation == usageGeneration && File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(credential.Bytes)) {
                    directUsage[id] = (fresh, failure, DateTimeOffset.UtcNow, afterReset && !creditsConfirmed, reportedPlan);
                    if (creditsConfirmed && (afterReset || reconcileReset)) resetNeedsRefresh.TryRemove(id, out _);
                }
            }
            if (afterReset && !creditsConfirmed) failure ??= "重置次数尚未确认，请刷新后核对。";
            return failure;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch {
            const string message = "读取账号信息失败，请检查登录文件、网络或重新授权。";
            lock (usageStateLock) { if (generation == usageGeneration) directUsage[id] = (null, message, DateTimeOffset.UtcNow, afterReset, null); }
            return message;
        } finally {
            if (subscriptionTask != null) await subscriptionTask;
            if (entered) usageReads.Release();
            if (accountEntered) accountRead.Release();
        }
    }
    private async Task RefreshSubscriptionAsync(Guid id, LoginCredential credential, int generation, bool force, bool quiet, CancellationToken ct) {
        var checkedAt = DateTimeOffset.UtcNow;
        subscriptions.TryGetValue(id, out var previous);
        if (previous != null && !ShouldRefreshSubscription(previous.Status, previous.Snapshot, previous.At, checkedAt, force)) return;
        lock (usageStateLock) {
            if (generation != usageGeneration) return;
            if (!quiet || previous == null) subscriptions[id] = previous?.ConfirmedFree == true ? previous : new(previous?.Snapshot, previous?.PlanType, "checking", null, previous?.At ?? checkedAt);
        }
        SubscriptionEntry next;
        // A failed check may keep a valid snapshot, but never certify it as fresh.
        // Prefer the last server date over the older date embedded in login credentials.
        SubscriptionSnapshot? Retained() => previous?.ConfirmedFree == true ? null : previous?.Snapshot is { } last && last.ActiveUntil > checkedAt ? last
            : credential.SubscriptionActiveUntil is { } until && until > checkedAt
                ? new SubscriptionSnapshot(until, checkedAt, "login_snapshot", false) : null;
        try {
            var result = await subscriptionReader.ReadAsync(credential, ct);
            var snapshot = result.ActiveUntil is { } until ? new SubscriptionSnapshot(until, checkedAt, result.Source, result.IsVerified) : null;
            var retained = Retained();
            next = result.IsConfirmedFree(checkedAt) ? new(null, "free", "verified", null, checkedAt, SubscriptionIdentity(credential)) : snapshot != null ? new(snapshot, result.PlanType, result.IsVerified ? "verified" : "login_snapshot", null, checkedAt)
                : previous?.ConfirmedFree == true && result.PlanType == null ? previous with { Error = "订阅状态暂未刷新，请稍后重试。" }
                : new(retained, result.PlanType ?? previous?.PlanType, retained == null ? "unavailable" : "stale",
                    "官方订阅接口暂未返回有效期，请稍后刷新核验。", checkedAt);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch {
            var retained = Retained();
            next = previous?.ConfirmedFree == true ? previous with { Error = "订阅状态暂未刷新，请稍后重试。" } : new(retained, previous?.PlanType, retained == null ? "unavailable" : "stale",
                "订阅有效期尚未核验，请检查网络或重新授权后刷新。", checkedAt);
        }
        lock (usageStateLock) {
            try {
                var path = CredentialPath(id);
                if (generation == usageGeneration && File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(credential.Bytes)) subscriptions[id] = next;
            } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (!quiet) context.Post(_ => { if (!usageLifetime.IsCancellationRequested) Changed?.Invoke(); }, null);
    }
    internal static bool ShouldRefreshSubscription(string status, SubscriptionSnapshot? snapshot,
        DateTimeOffset cachedAt, DateTimeOffset now, bool force) => force || status == "checking" ||
        snapshot is { Source: "login_snapshot" } login && login.ActiveUntil <= now || now - cachedAt >= TimeSpan.FromMinutes(30);
    private int AdvanceUsageGeneration(bool clear = false) {
        lock (usageStateLock) {
            if (clear) { directUsage.Clear(); usageRevisions.Clear(); planHints.Clear(); credentialFingerprints.Clear(); subscriptions.Clear(); }
            return ++usageGeneration;
        }
    }
    internal static string Fingerprint(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    private void DetectChangedCredentials() {
        if (core == null || !initialized || usageLifetime.IsCancellationRequested) return;
        foreach (var row in core.State.Accounts) {
            var id = row.Profile.Id;
            if (!credentialFingerprints.TryGetValue(id, out var observed)) continue;
            string? current = null; string? identity = null;
            try {
                var path = CredentialPath(id); SecureFiles.RejectLinks(path);
                if (File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024) { var credential = LoginCredential.Read(path); current = Fingerprint(credential.Bytes); identity = SubscriptionIdentity(credential); }
            } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (current == observed) continue;
            lock (usageStateLock) {
                if (credentialFingerprints.TryGetValue(id, out var latest) && latest == observed) {
                    ++usageGeneration;
                    credentialFingerprints.TryRemove(id, out _); planHints.TryRemove(id, out _); directUsage.TryRemove(id, out _); usageRevisions.TryRemove(id, out _);
                    if (!subscriptions.TryGetValue(id, out var verified) || !verified.ConfirmedFree || verified.Identity != identity) subscriptions.TryRemove(id, out _);
                }
            }
        }
    }
    private string CredentialPath(Guid id) => Path.Combine(dataPath, "accounts", id.ToString().ToUpperInvariant(), "auth.json");
    public string ExportAccount(Guid id, AccountExportFormat format)
    {
        var row = State.Accounts.FirstOrDefault(account => account.Profile.Id == id)
            ?? throw new IOException("此账号已删除，请刷新列表后重试。");
        return AccountExport.Build(LoginCredential.Read(CredentialPath(id)), row, format);
    }
    private static async Task<Usage> ReadOfficialUsageAsync(LoginCredential credential, CancellationToken ct) {
        using var reader = new OfficialUsageReader(); return await reader.ReadAsync(credential, ct);
    }

    public GuardedAccountClient(string hostPath, string dataPath, string? activeHome = null,
        IDesktopOperations? desktop = null, ILoginValidator? validator = null,
        IResetCreditService? resetCredits = null, Func<LoginCredential, CancellationToken, Task<Usage>>? usageReader = null,
        ISubscriptionReader? subscriptionReader = null, Func<string>? authorizationAccentPreference = null)
    {
        this.dataPath = SecureFiles.ResolveStorageRoot(dataPath);
        try {
            SecureFiles.RejectLinks(RepairPreference);
            automaticSessionRepair = System.Text.Json.JsonSerializer.Deserialize<bool>(File.ReadAllBytes(RepairPreference));
        } catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            automaticSessionRepair = false;
            error = "无法读取自动修复设置，已暂时关闭修复。请在设置中重新选择。";
        }
        this.desktop = new(desktop ?? new DesktopController(ct => DesktopController.DiscoverAsync(null, ct)), this.dataPath);
        try {
            SecureFiles.RejectLinks(TaskPreference);
            var saved = System.Text.Json.JsonSerializer.Deserialize<LiveTaskOptions>(File.ReadAllBytes(TaskPreference));
            if (saved is { Enabled: true }) this.desktop.Options = saved;
        } catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            error = "无法读取任务设置，实时检测和自动续跑已关闭。请在设置中重新选择。";
        }
        ReadSwitchConfig();
        this.validator = validator ?? new OnlineLoginValidator();
        directUsageEnabled = validator == null || resetCredits != null || usageReader != null || subscriptionReader != null;
        this.resetCredits = resetCredits ?? new OfficialResetCredits(dataPath: this.dataPath); ownsResetCredits = resetCredits == null;
        this.usageReader = usageReader ?? ReadOfficialUsageAsync;
        this.subscriptionReader = subscriptionReader ?? new OfficialSubscriptionReader(); ownsSubscriptionReader = subscriptionReader == null;
        this.activeHome = SecureFiles.ResolveStorageRoot(activeHome ?? Environment.GetEnvironmentVariable("CODEX_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"));
        runtimeFactory = () => new HostedRuntime(new CoreClient(hostPath, this.dataPath, this.activeHome, this, null, storageRootsResolved: true, nativeAccountApi: directUsageEnabled) {
            AuthorizationAccentPreference = authorizationAccentPreference
        });
    }

    internal GuardedAccountClient(string dataPath, string activeHome, Func<IAccountRuntime> runtimeFactory,
        IResetCreditService resetCredits, Func<LoginCredential, CancellationToken, Task<Usage>> usageReader, ILoginValidator validator,
        ISubscriptionReader? subscriptionReader = null, TimeSpan? loginCancellationTimeout = null, IDesktopOperations? desktop = null)
        : this("", dataPath, activeHome, desktop: desktop, validator: validator, resetCredits: resetCredits, usageReader: usageReader, subscriptionReader: subscriptionReader ?? new EmptySubscriptionReader())
    {
        this.runtimeFactory = runtimeFactory;
        if (loginCancellationTimeout is { } timeout) this.loginCancellationTimeout = timeout;
    }

    public async Task InitializeAsync()
    {
        var runtime = runtimeFactory();
        usageRevisions.Clear(); initialCycleMayReset = false;
        core = runtime; initialized = false; runtime.Changed += Notify;
        try { await runtime.InitializeAsync(); initialized = true; Notify(); ScheduleRecovery(); }
        catch { runtime.Changed -= Notify; await runtime.DisposeAsync(); if (core == runtime) core = null; throw; }
    }

    private async Task StopCoreAsync()
    {
        if (core != null) {
            var runtime = core;
            if (initialized) pausedState = runtime.State;
            initialized = false; runtime.Changed -= Notify;
            // Keep the runtime assigned until disposal completes so initialization cannot overlap it.
            await runtime.DisposeAsync(); core = null;
        }
    }

    private async Task ResetQuotaAsync(Guid id, string? selectedCardId)
    {
        if (core == null || core.State.IsMutating || core.State.IsAddingAccount) return;
        if (resetNeedsRefresh.ContainsKey(id)) { error = "上次重置结果尚待核对，请先点击刷新，再决定是否重置。"; return; }
        var account = State.Accounts.FirstOrDefault(row => row.Profile.Id == id)
            ?? throw new IOException("该账号已不存在，请刷新列表。");
        busy = true; error = null; Notify();
        var generation = AdvanceUsageGeneration();
        var succeeded = false; var hostStopped = false;
        try {
            await StopCoreAsync(); hostStopped = true;
            var credential = LoginCredential.Read(CredentialPath(id));
            await resetCredits.ConsumeAsync(credential, selectedCardId, usageLifetime.Token);
            succeeded = true;
            resetNeedsRefresh[id] = 0;
            // Do not show the old count while the confirmed result is being refreshed.
            directUsage[id] = (account.Usage, null, DateTimeOffset.UtcNow, true, account.PlanType);
            var refreshError = await RefreshDirectUsageAsync(id, generation, afterReset: true);
            if (refreshError != null) error = "重置请求已成功，但最新额度或次数尚未完整读取，请刷新后核对。";
        } catch (Exception ex) {
            if (ex is not ResetCreditException || ((ResetCreditException)ex).OutcomeUncertain) resetNeedsRefresh[id] = 0;
            var knownCount = (ex as ResetCreditException)?.AvailableCount;
            directUsage[id] = (account.Usage is { } prior ? prior with { ResetCreditsRemaining = knownCount, ResetCreditsExpireAt = null, ResetCards = null } : null,
                "请刷新次数和额度核对。", DateTimeOffset.UtcNow, knownCount == null, account.PlanType);
            error = ex is ResetCreditException safe ? safe.Message : hostStopped ? "重置未能完成，请刷新次数和额度核对后再操作。" : "未能停止账号服务，本次未执行重置。请重新打开工具。";
        } finally {
            try { if (hostStopped) await InitializeAsync(); }
            catch { error = (succeeded ? "重置请求已成功。" : "重置操作未完成。") + "账号服务恢复失败，请重新打开本工具后核对额度。"; }
        }
    }

    private Task RefreshAccountsAsync(Guid? accountId, bool quiet) {
        lock (commandStateLock) {
            if (stopping || cancellingLogin || busy || foregroundWaiting != 0 || core == null || !initialized || core.State.IsMutating || core.State.IsAddingAccount)
                return Task.CompletedTask;
            var tasks = State.Accounts.Where(row => accountId == null || row.Profile.Id == accountId).Select(row => {
                var id = row.Profile.Id;
                if (manualReads.TryGetValue(id, out var existing)) return existing;
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                manualReads[id] = completion.Task;
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(usageLifetime.Token);
                manualReadCancellation[id] = cancellation;
                _ = ReadManualAccountAsync(id, quiet, Volatile.Read(ref usageGeneration), completion, cancellation);
                return completion.Task;
            }).ToArray();
            return Task.WhenAll(tasks);
        }
    }
    private async Task ReadManualAccountAsync(Guid id, bool quiet, int generation, TaskCompletionSource completion, CancellationTokenSource cancellation) {
        // Yield until the request is registered; no UI-wide command lock is held during network I/O.
        await Task.Yield();
        try {
            var runtime = core;
            if (runtime != null && generation == Volatile.Read(ref usageGeneration)) {
                try {
                    await usageReads.WaitAsync(cancellation.Token);
                    try { await runtime.RefreshAccountCredentialAsync(id, cancellation.Token); }
                    finally { usageReads.Release(); }
                }
                catch { /* The direct reader below reports the account-specific failure. */ }
            }
            await ReadRevisionAsync(id, Math.Max(1, core?.State.UsageRefreshRevision ?? 1), generation,
                reconcileReset: true, quiet: quiet, cancellation: cancellation.Token);
        } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { completion.TrySetException(ex); }
        finally {
            lock (commandStateLock) { manualReads.Remove(id); manualReadCancellation.Remove(id); }
            cancellation.Dispose();
            completion.TrySetResult();
            if (!usageLifetime.IsCancellationRequested) context.Post(_ => Notify(), null);
        }
    }
    private async Task StopManualReadsAsync() {
        Task[] reads;
        lock (commandStateLock) {
            reads = manualReads.Values.ToArray();
            foreach (var cancellation in manualReadCancellation.Values) cancellation.Cancel();
        }
        await Task.WhenAll(reads);
    }
    public Task ResetCardAsync(Guid accountId, string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) throw new IOException("请先选择可用的重置卡。");
        return ExecuteAsync("resetQuota", accountId, null, null, cardId);
    }

    public Task CommandAsync(string command, Guid? accountID = null, bool? value = null, string? language = null)
        => ExecuteAsync(command, accountID, value, language, null);

    private async Task ExecuteAsync(string command, Guid? accountID, bool? value, string? language, string? selectedCardId)
    {
        if (command is "switchWait" or "switchNow" or "switchCancel") {
            taskGuard?.Decide(command, language);
            return;
        }
        if (command == "resumeCancel") {
            (taskGuard?.Recovery ?? lastRecovery)?.Cancel(language);
            return;
        }
        var reauthorizing = command == "authorizeSwitch";
        if (reauthorizing) command = "switch";
        var intervalSetting = command == "quotaRefreshInterval";
        if (intervalSetting && (!int.TryParse(language, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes) || minutes is < 0 or > 1440))
            throw new IOException("刷新间隔须为 1–1440 的整数分钟；禁用请选择禁用选项。");
        if (directUsageEnabled && command is "refresh" or "refreshQuiet") {
            var start = DateTimeOffset.UtcNow;
            var generation = Volatile.Read(ref usageGeneration);
            await RefreshAccountsAsync(accountID, command == "refreshQuiet");
            if (accountID == null) _ = OfferQuotaSwitchAsync(start, generation);
            if (accountID == null || accountID == State.ActiveAccountID) ScheduleRecovery();
            return;
        }
        // Cancellation must reach the login even when its start acknowledgement
        // or another ordinary command is still waiting on the shared transport.
        if (command == "cancelAdd") { await CancelAddingAccountAsync(); return; }
        if (cancellingLogin || !await EnterCommandsAsync(command)) {
            if (command is "switchPolicy" or "quotaRecovery" or "liveThreads" or "automaticSessionRepair" or "liveTaskDetection" or "resumeInterruptedTasks" or "autoSwitchLowQuota")
                throw new IOException("当前操作完成后才能更改切号设置。");
            if (intervalSetting) throw new IOException("请等待当前账号操作完成后再保存刷新间隔。");
            return;
        }
        try {
            if (core == null) throw new IOException("Account core is unavailable. Restart the app.");
            if (command == "resumeRetry") {
                if (lastRecovery == null || string.IsNullOrEmpty(language) || core.State.ActiveAccountID != recoveryAccount ||
                    !core.State.ActiveIdentityConfirmed || !desktop.Options.Resume || core.State.IsAddingAccount || core.State.IsMutating)
                    throw new IOException("当前登录或任务状态已改变，不能重试。");
                busy = true; error = null; Notify();
                var result = await lastRecovery.RunAsync(language,ReportSwitch,usageLifetime.Token);
                ReportSwitch(new(100,"续跑检查完成。",result,Sessions:lastRecovery.Rows));
                return;
            }
            if (command is "switch" or "restart" or "remove" or "resetQuota" or "add" or "register") {
                lastRecovery = null; recoveryAccount = null;
                busy = true;
                try { await StopManualReadsAsync(); }
                finally { busy = false; }
            }
            if (command == "remove" && !core.State.Accounts.Any(row => row.Profile.Id == accountID)) return;
            if (command == "add") Notify();
            if (command == "dismissError") error = null;
            if (command is "switchPolicy" or "quotaRecovery" or "liveThreads") {
                await ConfigureSwitchAsync(command, accountID, language);
                return;
            }
            if (command is "liveTaskDetection" or "resumeInterruptedTasks" or "autoSwitchLowQuota" && value is bool on) {
                var previous = desktop.Options;
                var updated = command switch {
                    "liveTaskDetection" => previous with { Enabled = on, Resume = on && previous.Resume, AutoSwitch = on && previous.AutoSwitch },
                    "resumeInterruptedTasks" => previous with { Resume = previous.Enabled && on },
                    _ => previous with { AutoSwitch = previous.Enabled && on }
                };
                SecureFiles.AtomicWrite(TaskPreference, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(updated));
                desktop.Options = updated;
                if (!updated.Enabled) { liveThreads = []; ClearRecoveries(); }
                proposedSwitch = null; cancelledSource = null;
                return;
            }
            if (command == "automaticSessionRepair" && value is bool enabled) {
                SecureFiles.AtomicWrite(RepairPreference, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(enabled));
                automaticSessionRepair = enabled;
                return;
            }
            if (command == "resetQuota") { if (accountID is { } resetId) await ResetQuotaAsync(resetId, selectedCardId); return; }
            Func<CancellationToken, Task>? checkBeforeClose = null;
            if (command is "switch" or "restart") {
                if (accountID == null || core.State.IsMutating || core.State.IsAddingAccount ||
                    !core.State.Accounts.Any(a => a.Profile.Id == accountID) ||
                    command == "restart" && accountID != State.ActiveAccountID) return;
                busy = true; error = null; Notify();
                if (reauthorizing && !await RenewSwitchTargetAsync(core, accountID.Value)) return;
                var automatic = command == "switch" && language?.StartsWith("quota-", StringComparison.Ordinal) == true;
                var plan = automatic ? proposedSwitch : null;
                proposedSwitch = null;
                if (automatic && (plan == null || !desktop.Options.AutoSwitch || plan.To != accountID ||
                    plan.From != State.ActiveAccountID || plan.Ticket != language || DateTimeOffset.UtcNow - plan.At > TimeSpan.FromSeconds(30))) {
                    ReportSwitch(new(0, "已跳过过期的切号请求。", Activity: "cancelled"));
                    return;
                }
                var targetName = automatic ? State.Accounts.Single(row => row.Profile.Id == accountID).Profile.DisplayName : null;
                taskGuard = new SwitchTaskGuard(desktop, desktop.Options, automaticTarget: targetName, whileRunning: switchConfig.Policy.WhileRunning);
                var decision = await taskGuard.ConfirmAsync(SwitchProgressChanged, command == "restart", usageLifetime.Token);
                if (decision == "switchCancel" && plan != null) cancelledSource = plan.From;
                if (decision is "switchCancel" or "deferred") return;
                checkBeforeClose = async ct => {
                    if (plan != null) await ValidateQuotaSwitchAsync(plan, ct);
                    await taskGuard.CheckAgainAsync(ct);
                };
            }
            if (command == "restart") {
                if (accountID == null || accountID != State.ActiveAccountID || core.State.IsMutating || core.State.IsAddingAccount) return;
                if (QuotaReadException.IsAuthenticationFailure(State.Accounts.FirstOrDefault(row => row.Profile.Id == accountID)?.UsageError))
                    throw new IOException("该账号登录已失效，请先重新授权。");
                busy = true; error = null; AdvanceUsageGeneration(); Notify();
                await checkBeforeClose!(usageLifetime.Token);
                ReportSwitch(new(30, "正在关闭 Codex 并等待退出…"));
                await desktop.CloseAsync(usageLifetime.Token);
                if (!automaticSessionRepair) {
                    ReportSwitch(new(88, "正在启动 Codex…"));
                    await desktop.OpenAsync(usageLifetime.Token);
                    ReportSwitch(new(100, "Codex 已重启。", SessionVisibilityRepair.DisabledNotice));
                    return;
                }
                using (var maintenance = new SessionVisibilityRepair(activeHome, usageLifetime.Token)) {
                    var credential = LoginCredential.Read(Path.Combine(activeHome, "auth.json"));
                    await Task.Run(() => maintenance.Apply(credential, ReportSwitch), usageLifetime.Token);
                    ReportSwitch(new(88, "正在启动 Codex…"));
                    try { await desktop.OpenAsync(usageLifetime.Token); }
                    catch { await desktop.CloseAsync(CancellationToken.None); maintenance.Restore(); throw; }
                    ReportSwitch(new(100, "Codex 已重启。", maintenance.ProjectNotice));
                }
                return;
            }
            if (command != "switch") {
                if (command == "refresh") foreach (var entry in directUsage.Where(x => x.Value.Usage == null).ToArray()) directUsage.TryRemove(entry.Key, out _);
                try { await core.CommandAsync(command, accountID, value, language); }
                catch when (command == "add" && cancellingLogin) { return; }
                if (command == "remove" && accountID is { } removed) {
                    if (!core.State.Accounts.Any(r => r.Profile.Id == removed)) UpdateSwitchHistory(removed, remove:true);
                    AdvanceUsageGeneration(); directUsage.TryRemove(removed, out _); usageRevisions.TryRemove(removed, out _); planHints.TryRemove(removed, out _); credentialFingerprints.TryRemove(removed, out _); resetNeedsRefresh.TryRemove(removed, out _); subscriptions.TryRemove(removed, out _); }
                return;
            }
            if (accountID == null || core.State.IsMutating || core.State.IsAddingAccount) return;
            DetectChangedCredentials();
            if (QuotaReadException.IsAuthenticationFailure(State.Accounts.FirstOrDefault(row => row.Profile.Id == accountID)?.UsageError)) {
                error = "该账号登录已失效，请先重新授权后再切换。";
                if (!reauthorizing) OfferAuthorization(accountID.Value);
                return;
            }
            // Invalidate pending results, not the account information already on
            // screen. Keep it until fresh results arrive after the handoff.
            busy = true; error = null; AdvanceUsageGeneration(); usageRevisions.Clear(); Notify();
            await core.CommandAsync("dismissError");
            SwitchProgress? completed = null;
            transaction = new GuardedSwitch(Path.Combine(dataPath, "accounts", accountID.Value.ToString().ToUpperInvariant()), activeHome, validator, desktop,
                p => { if (p.Percent == 100) completed = p; else ReportSwitch(p); }, automaticSessionRepair, checkBeforeClose);
            Exception? transportError = null;
            try { await core.CommandAsync(command, accountID); }
            catch (Exception ex) { transportError = ex; }
            if (transaction.RequiresAuthorization && !reauthorizing) {
                error = "目标账号的登录已失效，请重新授权。当前登录已保留。";
                OfferAuthorization(accountID.Value);
                return;
            }
            if (transaction.CloseAttempted && !transaction.OpenSucceeded) {
                var failure = core.State.Error ?? transportError?.Message ?? "切换未完成。 / Switch failed.";
                await StopCoreAsync();
                try {
                    await desktop.CloseAsync(CancellationToken.None);
                    transaction.RestoreCredential();
                    await InitializeAsync(); // Re-read restored identity; never edit a live host's cached registry.
                    await desktop.OpenAsync(CancellationToken.None);
                    error = failure + "\n已恢复原登录并重新打开 Codex。 / Previous login restored.";
                } catch {
                    error = failure + "\n自动恢复未完成。请手动打开 Codex 并核对当前账号。 / Recovery needs manual attention.";
                    if (core == null) await InitializeAsync();
                }
            } else if (transportError != null) { throw transportError; }
            else if (transaction.OpenSucceeded && completed != null && core.State.Error == null) {
                // The host has acknowledged the handoff. A continuation failure
                // cannot roll back an already successful account change.
                UpdateSwitchHistory(accountID.Value, remove:false);
                liveThreads = [];
                var notice = completed.Notice;
                if (taskGuard!.NeedsResume && desktop.Stop is { } stop && transaction.LaunchedLogin is { } login) {
                    ReportSwitch(new(95, "正在核对中断的任务，等待 Codex 就绪…"));
                    var result = core.State.ActiveAccountID == accountID
                        ? await taskGuard.ResumeAsync(stop, login.Account, login.Email, usageLifetime.Token, ReportSwitch)
                        : "当前账号尚未确认，已跳过自动续跑。";
                    notice = string.IsNullOrEmpty(notice) ? result : notice + "\n" + result;
                }
                lastRecovery = taskGuard.Recovery;
                recoveryAccount = accountID;
                ReportSwitch(completed with { Notice = notice ?? desktop.LaunchNotice, Sessions = lastRecovery?.Rows });
            }
        } finally {
            taskGuard = null; transaction?.Dispose(); transaction = null; busy = false; ExitCommands(); Notify();
        }
    }

    private async Task<bool> EnterCommandsAsync(string command)
    {
        Task wait;
        lock (commandStateLock) {
            if (stopping || cancellingLogin || Volatile.Read(ref foregroundWaiting) != 0) return false;
            if (commands.Wait(0)) { activeCommand = command; return true; }
            if (activeCommand != "automaticQuotaRefresh") return false;
            // Ownership and the single foreground reservation change together.
            // No click can observe a held gate without its background owner, and
            // another command cannot steal a gate released to this waiter.
            Volatile.Write(ref foregroundWaiting, 1);
            wait = commands.WaitAsync(usageLifetime.Token);
            if (command is "remove" or "add" or "import" or "switch" or "restart" or "resetQuota") {
                // Invalidate first: even a reader that completes during cancellation cannot publish stale data.
                AdvanceUsageGeneration();
                automaticUsageCancellation?.Cancel();
            }
        }
        Notify();
        try {
            await wait;
            lock (commandStateLock) {
                if (stopping || cancellingLogin) {
                    Volatile.Write(ref foregroundWaiting, 0); commands.Release(); return false;
                }
                activeCommand = command;
                Volatile.Write(ref foregroundWaiting, 0);
            }
            return true;
        } catch (OperationCanceledException) when (usageLifetime.IsCancellationRequested) {
            lock (commandStateLock) { Volatile.Write(ref foregroundWaiting, 0); }
            return false;
        } catch {
            lock (commandStateLock) { Volatile.Write(ref foregroundWaiting, 0); }
            Notify(); throw;
        }
    }
    private void ExitCommands() {
        lock (commandStateLock) {
            activeCommand = null; Volatile.Write(ref foregroundWaiting, 0); commands.Release();
        }
    }

    private async Task CancelAddingAccountAsync()
    {
        if (!await loginCancellation.WaitAsync(0)) return;
        try {
            var runtime = core;
            if (runtime == null || !initialized || (!runtime.State.IsAddingAccount && activeCommand != "add")) return;
            cancellingLogin = true; error = null; Notify();
            try {
                // A command acknowledgement alone is insufficient: cleanup must
                // have published the end of the login before controls are enabled.
                using var timeout = new CancellationTokenSource(loginCancellationTimeout);
                // A just-sent add may not have published its first snapshot yet.
                // Wait for that start, or stop the owned host if the start itself hangs.
                while (!runtime.State.IsAddingAccount && activeCommand == "add") await Task.Delay(20, timeout.Token);
                if (!runtime.State.IsAddingAccount) return;
                await runtime.CommandAsync("cancelAdd").WaitAsync(timeout.Token);
                while (runtime.State.IsAddingAccount || activeCommand == "add") await Task.Delay(20, timeout.Token);
            } catch {
                // A damaged/older host must not strand the UI. Stop only the owned
                // host tree, then reread its registry. Never write the live login.
                if (core != runtime) return;
                await StopCoreAsync();
                pausedState = pausedState with { IsAddingAccount = false, IsMutating = false };
                await commands.WaitAsync();
                try { if (!usageLifetime.IsCancellationRequested) await InitializeAsync(); }
                catch { error = "登录等待已停止，账号服务暂未恢复。请重新打开工具；已有账号和当前登录未被删除。"; }
                finally { commands.Release(); }
            }
        } finally { cancellingLogin = false; loginCancellation.Release(); Notify(); }
    }

    public Task<ImportResult> ImportFilesAsync(string[] paths) => ImportAsync(() => AccountImport.ParseFiles(paths));
    public Task<ImportResult> ImportTextAsync(string json) => ImportAsync(() => AccountImport.ParseText(json));

    private async Task<ImportResult> ImportAsync(Func<LoginCredential[]> parse)
    {
        if (!await EnterCommandsAsync("import")) throw new IOException("请等待当前操作完成。 / Another operation is running.");
        try {
            if (core?.State.IsMutating == true || core?.State.IsAddingAccount == true)
                throw new IOException("请先完成或取消登录操作。 / Finish the current login first.");
            busy = true; error = null; Notify();
            var credentials = parse(); // Fully parse before stopping or writing anything. Pasted text is never saved to a temporary file.
            AdvanceUsageGeneration(clear: true);
            await StopCoreAsync();
            try { return AccountImport.CommitResolved(dataPath, activeHome, credentials); }
            finally { await InitializeAsync(); }
        } finally { busy = false; ExitCommands(); Notify(); }
    }

    public Task CloseAsync(CancellationToken ct) => transaction?.CloseAsync(ct)
        ?? Task.FromException(new IOException("A validated switch is required."));
    public Task OpenAsync(CancellationToken ct) => transaction?.OpenAsync(ct)
        ?? Task.FromException(new IOException("A validated switch is required."));
    public async ValueTask DisposeAsync() {
        Task? automatic;
        lock (commandStateLock) { stopping = true; automatic = automaticUsageTask; }
        usageLifetime.Cancel(); recoveryTimer?.Dispose();
        if (automatic != null) await automatic;
        if (recoveryTask != null) await recoveryTask;
        Task[] reads; lock (commandStateLock) reads = manualReads.Values.ToArray();
        await Task.WhenAll(reads);
        // A pending add can own commands until the host stops. Cancel it first;
        // taking that gate before stopping the login would deadlock shutdown.
        await CancelAddingAccountAsync();
        await loginCancellation.WaitAsync();
        try {
            await commands.WaitAsync();
            try { await StopCoreAsync(); }
            finally { commands.Release(); }
        } finally { loginCancellation.Release(); }
        (validator as IDisposable)?.Dispose(); if (ownsResetCredits) (resetCredits as IDisposable)?.Dispose();
        if (ownsSubscriptionReader) (subscriptionReader as IDisposable)?.Dispose();
        commands.Dispose(); loginCancellation.Dispose(); usageReads.Dispose(); usageLifetime.Dispose();
    }
    internal sealed class HostedRuntime(CoreClient client) : IAccountRuntime {
        public AccountSnapshot State => client.State;
        public string? AuthorizedFingerprint => client.AuthorizedFingerprint;
        public event Action? Changed { add => client.Changed += value; remove => client.Changed -= value; }
        public Task InitializeAsync() => client.InitializeAsync();
        public Task RefreshAccountCredentialAsync(Guid id, CancellationToken ct) => client.RefreshAccountCredentialAsync(id, ct);
        public Task CommandAsync(string command, Guid? accountID = null, bool? value = null, string? language = null) => client.CommandAsync(command, accountID, value, language);
        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
    private sealed class EmptySubscriptionReader : ISubscriptionReader {
        public Task<SubscriptionLookup> ReadAsync(LoginCredential credential, CancellationToken ct) => Task.FromResult(new SubscriptionLookup(credential.AccountID, null, null, "unavailable"));
    }
}

internal interface IAccountRuntime : IAccountClient, IAsyncDisposable { string? AuthorizedFingerprint => null; Task InitializeAsync(); Task RefreshAccountCredentialAsync(Guid id, CancellationToken ct) => Task.CompletedTask; }
