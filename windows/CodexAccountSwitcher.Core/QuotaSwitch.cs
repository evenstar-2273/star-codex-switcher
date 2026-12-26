namespace CodexAccountSwitcher.Core;

public sealed record AccountLimit(Guid Id, int Short, int Week);
public sealed record SwitchPolicy(int Short, int Week, AccountLimit[] Overrides, string[] Rules, string[] Plans, bool WithoutCreditFirst,
    Guid[]? AccountIds = null, bool WhileRunning = false)
{
    public static SwitchPolicy Default => new(20, 20, [], [], ["pro","plus","go","team","business","enterprise","edu","free"], false);
    // Null follows the full account list. Empty is an explicit selection of nobody.
    public bool Includes(Guid id) => AccountIds == null || AccountIds.Contains(id);
    internal bool Valid() => Short is >= 0 and <= 100 && Week is >= 0 and <= 100 &&
        (AccountIds == null || !AccountIds.Contains(Guid.Empty) && AccountIds.Distinct().Count() == AccountIds.Length) &&
        Overrides != null && Overrides.All(v => v != null && v.Id != Guid.Empty && v.Short is >= 0 and <= 100 && v.Week is >= 0 and <= 100) &&
        Overrides.DistinctBy(v => v.Id).Count() == Overrides.Length &&
        Rules != null && Rules.All(k => k is "plan" or "expiry" or "remaining" or "credit") && Rules.Distinct().Count() == Rules.Length &&
        Plans is { Length: > 0 } && Plans.All(p => Default.Plans.Contains(p)) && Plans.Distinct().Count() == Plans.Length;
    public AccountLimit Limits(Guid id) => Overrides.FirstOrDefault(o => o.Id == id) ?? new(id,Short,Week);
}
internal sealed record SwitchConfig(SwitchPolicy Policy, Dictionary<Guid,long> LastUsed, QuotaWatch[] Watches);

// Only fresh observations can authorize a handoff. Thresholds are compared
// separately, including for single-window plans. Unknown windows never count as zero.
internal sealed record QuotaSwitch(Guid From, Guid To, string Ticket, DateTimeOffset At)
{
    private sealed record Candidate(Guid Id, int Margin, int Minimum, double Average, int Remaining, int Plan, DateTime Expiry, bool Credit, long Used);
    private static Candidate? Measure(Guid id, Usage? usage, DateTimeOffset now, SwitchPolicy policy, AccountRow? row = null, long used = 0)
    {
        if (usage == null) return null;
        var windows = usage.DisplayWindows().ToArray();
        if (windows.Length == 0 || windows.Any(w => w.Seconds <= 0 || w.RemainingPercent is < 0 or > 100 || w.ResetsAt <= now)) return null;
        var limits = policy.Limits(id);
        var margin = windows.Min(w => w.RemainingPercent - (w.Seconds >= 604740 ? limits.Week : limits.Short));
        var remaining = windows.FirstOrDefault(w => w.Seconds < 604740)?.RemainingPercent ??
            (windows.Length == 1 ? windows[0].RemainingPercent : -1);
        var plan = (usage.PlanType ?? row?.PlanType ?? "").ToLowerInvariant();
        var key = new[] { "enterprise","business","team","edu","go","plus","pro","free" }.FirstOrDefault(p => plan.Contains(p,StringComparison.Ordinal));
        var rank = Array.IndexOf(policy.Plans,key);
        var credit = usage.ResetCreditsRemaining is not <= 0 && (usage.ResetCards is { Length: > 0 } cards
            ? cards.Any(c => c.Status == "available" && c.ResetType == "codexRateLimits" && (c.ExpiresAt == null || c.ExpiresAt > now))
            : usage.ResetCreditsRemaining > 0 && (usage.ResetCreditsRemaining > 1 || usage.ResetCreditsExpireAt == null || usage.ResetCreditsExpireAt > now));
        return new(id, margin, windows.Min(w => w.RemainingPercent), windows.Average(w => w.RemainingPercent), remaining,
            rank < 0 ? int.MaxValue : rank, row?.Subscription?.ActiveUntil.LocalDateTime.Date ?? DateTime.MaxValue, credit, used);
    }
    internal static int? Margin(Guid id, Usage? usage, DateTimeOffset now, SwitchPolicy policy) => Measure(id,usage,now,policy)?.Margin;
    internal static QuotaSwitch? Select(AccountSnapshot state, Func<Guid, Usage?> fresh, DateTimeOffset now, Dictionary<Guid,long>? lastUsed = null)
    {
        if (!state.ActiveIdentityConfirmed || state.ActiveAccountID is not Guid from ||
            state.IsAddingAccount || state.IsMutating || state.Error != null || !state.Settings.AutoSwitchLowQuota ||
            !state.Settings.LiveTaskDetection) return null;
        var policy = state.Settings.SwitchPolicy ?? SwitchPolicy.Default;
        if (!policy.Valid() || !policy.Includes(from)) return null;
        var eligible = state.Accounts.Where(row => policy.Includes(row.Profile.Id) && row.UsageError == null)
            .Select(row => Measure(row.Profile.Id, fresh(row.Profile.Id), now, policy, row, lastUsed?.GetValueOrDefault(row.Profile.Id) ?? 0))
            .OfType<Candidate>().ToArray();
        if (eligible.FirstOrDefault(row => row.Id == from)?.Margin is not <= 0) return null;
        var candidates = eligible.Where(row => row.Id != from && row.Margin > 0);
        IOrderedEnumerable<Candidate> order = policy.Rules.Length == 0
            ? candidates.OrderByDescending(c => c.Margin).ThenByDescending(c => c.Minimum).ThenByDescending(c => c.Average)
            : candidates.OrderBy(_ => 0);
        foreach (var rule in policy.Rules) order = rule switch {
            "plan" => order.ThenBy(c => c.Plan),
            "expiry" => order.ThenBy(c => c.Expiry),
            "remaining" => order.ThenByDescending(c => c.Remaining),
            "credit" => order.ThenBy(c => c.Credit == policy.WithoutCreditFirst),
            _ => order
        };
        var target = order.ThenBy(c => c.Used).FirstOrDefault();
        return target == null ? null : new(from, target.Id, "quota-" + Guid.NewGuid().ToString("N"), now);
    }
}
