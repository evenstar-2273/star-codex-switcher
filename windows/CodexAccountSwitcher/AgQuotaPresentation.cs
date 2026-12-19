using System;
using System.Linq;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

/// <summary>Keeps reported quota windows separate from model-level readings.</summary>
public static class AgQuotaPresentation
{
    public static AgQuota[] Windows(AgAccount account) => account.Quotas
        .Where(q => !string.IsNullOrWhiteSpace(q.Window) &&
            !(account.Plan.Equals("FREE", StringComparison.OrdinalIgnoreCase) && q.Window.Equals("5h", StringComparison.OrdinalIgnoreCase)))
        .DistinctBy(q => (q.Model.Trim().ToUpperInvariant(), q.Window.Trim().ToUpperInvariant()))
        .ToArray();

    public static AgQuota[] Models(AgAccount account) => (account.ModelQuotas ?? [])
        .Concat(account.Quotas.Where(q => string.IsNullOrWhiteSpace(q.Window)))
        .DistinctBy(q => (q.Model.Trim().ToUpperInvariant(), q.Percent, q.ResetAt))
        .ToArray();
}
