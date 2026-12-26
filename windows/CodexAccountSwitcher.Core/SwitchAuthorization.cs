namespace CodexAccountSwitcher.Core;

public sealed partial class GuardedAccountClient
{
    private void OfferAuthorization(Guid target) =>
        ReportSwitch(new(0, "目标账号的登录已失效。", Activity:"reauthorize", ChoiceId:target.ToString()));

    private async Task<bool> RenewSwitchTargetAsync(IAccountRuntime runtime, Guid target)
    {
        var before = LoginCredential.Read(CredentialPath(target));
        var previous = runtime.AuthorizedFingerprint;
        var original = runtime.State.ActiveAccountID;
        var activePath = Path.Combine(activeHome,"auth.json");
        var active = CredentialFiles.Exists(activePath) ? LoginCredential.Read(activePath) : null;
        await runtime.CommandAsync("dismissError");
        await runtime.CommandAsync("add",target);
        ReportSwitch(new(5, $"请在浏览器中授权 {before.Email}，完成后将继续切号。", Activity:"authorizing"));
        while (runtime.State.IsAddingAccount && runtime == core && initialized && !stopping && !cancellingLogin)
            await Task.Delay(100,usageLifetime.Token);
        if (runtime != core || !initialized || stopping || cancellingLogin) {
            ReportSwitch(new(0,"已取消授权。",Activity:"cancelled"));
            return false;
        }
        if (runtime.State.Error != null) return false;
        // The native OAuth callback writes a temporary profile. The host validates
        // the user/workspace and commits those exact bytes to the selected ID.
        var issued = runtime.AuthorizedFingerprint;
        if (issued == null || ReferenceEquals(issued,previous)) {
            ReportSwitch(new(0,"已取消授权。",Activity:"cancelled"));
            return false;
        }
        var saved = LoginCredential.Read(CredentialPath(target));
        var current = CredentialFiles.Exists(activePath) ? LoginCredential.Read(activePath) : null;
        if (issued != Fingerprint(saved.Bytes) || !CredentialRefreshPolicy.SameIdentity(before,saved) ||
            runtime.State.ActiveAccountID != original || (active == null) != (current == null) ||
            active != null && (!CredentialRefreshPolicy.SameIdentity(active,current!) ||
                !string.Equals(active.Email,current!.Email,StringComparison.OrdinalIgnoreCase))) {
            error = "授权期间账号发生变化，已停止切号。请核对当前登录。";
            return false;
        }
        directUsage.TryRemove(target,out _);
        DetectChangedCredentials();
        ReportSwitch(new(7,"授权成功，正在重新检查任务状态…"));
        return true;
    }
}
