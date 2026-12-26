using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexAccountSwitcher.Core;

// One instance per desktop application. A quota request never holds the storage lock.
// In particular a late network response cannot restore deleted accounts or overwrite a new login.
public sealed class AntigravityManager
{
    private sealed record Entry(AgAccount Account, AgCredential Login);
    private readonly string root;
    private readonly IAgNetwork network;
    private readonly IAgDesktop desktop;
    public event Action<string>? ProgressChanged;
    private void ReportProgress(string message) => ProgressChanged?.Invoke(message);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> requests = new();
    private readonly SemaphoreSlim switching = new(1, 1);
    private readonly Lock storage = new();
    private Guid? switchingId;
    private long catalogRevision;
    private string DirectoryPath => Path.Combine(root, "antigravity");
    private string FilePath => Path.Combine(DirectoryPath, "accounts.json");
    private string CliFile => Path.Combine(DirectoryPath, "cli-path");
    private string CliDirectory => Path.Combine(DirectoryPath, "bin");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private const string PendingError = "请使用对应的 Google 账号完成浏览器授权。";
    private static AgException Stale() => new("账号状态已变化，请刷新后重试。");

    public AntigravityManager(string storageRoot, IAgNetwork? network = null, IAgDesktop? desktop = null)
    {
        root = SecureFiles.ResolveStorageRoot(storageRoot);
        this.network = network ?? new AntigravityNetwork(FindCli, ReportProgress);
        this.desktop = desktop ?? new AntigravityDesktop();
    }

    private string? FindCli()
    {
        SecureFiles.RejectLinks(CliFile);
        var path = File.Exists(CliFile) ? File.ReadAllText(CliFile) : "";
        if (path.Length > 0 && AntigravityNetwork.Executable(path) is { } selected) return selected;
        return CachedCli() ?? AntigravityNetwork.FindCli();
    }

    private string? CachedCli()
    {
        var local = Path.Combine(CliDirectory, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
        SecureFiles.RejectLinks(local);
        return AntigravityNetwork.Executable(local);
    }

    private static bool ValidCli(string path) => AntigravityNetwork.Executable(path) != null;

    private List<Entry> Load()
    {
        SecureFiles.RejectLinks(FilePath);
        if (!File.Exists(FilePath)) return [];
        var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllBytes(FilePath));
        if (entries == null || entries.Any(e => e?.Account == null || e.Login == null || e.Account.Id == Guid.Empty
                || e.Account.Email == null || !AntigravityExchange.EmailValid(e.Account.Email)
                || !Same(e.Account.Email, e.Login.Email) || e.Account.Tags == null || e.Account.Quotas == null
                || e.Account.Name == null || e.Account.Plan == null || e.Account.Note == null || e.Account.Group == null
                || e.Account.Error == null || e.Login.AccessToken == null || (e.Account.Current && e.Account.DeletedAt != 0)
                || e.Login.RefreshToken == null || e.Account.Tags.Any(t => t == null)
                || e.Account.Quotas.Any(InvalidQuota) || e.Account.ModelQuotas?.Any(InvalidQuota) == true)
            || entries.Count(e => e.Account.Current) > 1 || entries.DistinctBy(e => e.Account.Id).Count() != entries.Count
            || entries.DistinctBy(e => e.Account.Email, StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new AgException("Antigravity 账号文件不完整，已保留原文件。");
        for (int i = 0; i < entries.Count; i++) {
            var account = entries[i].Account;
            var legacyModels = account.Quotas.Where(q => q.Window.Length == 0).ToArray();
            if (legacyModels.Length > 0) account = account with {
                Quotas = account.Quotas.Where(q => q.Window.Length > 0).ToArray(),
                ModelQuotas = account.ModelQuotas ?? legacyModels,
                QuotaSummaryStale = true
            };
            if (account.VerificationUrl != null) account = account with {
                VerificationUrl = account.RequiresVerification ? VerificationLink(account.VerificationUrl, account.Email) : null
            };
            entries[i] = entries[i] with { Account = account };
        }
        return entries;
    }

    private static bool InvalidQuota(AgQuota q) => q == null || q.Model == null || q.Window == null || q.Percent is < 0 or > 100;

    private T Store<T>(Func<List<Entry>, T> operation, bool write = false)
    {
        lock (storage) {
            var entries = Load();
            var result = operation(entries);
            if (write) {
                SecureFiles.CreatePrivateDirectory(DirectoryPath);
                SecureFiles.AtomicWrite(FilePath, JsonSerializer.SerializeToUtf8Bytes(entries));
                catalogRevision++;
            }
            return result;
        }
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static Entry Active(List<Entry> entries, Guid id) =>
        entries.Find(e => e.Account.Id == id && e.Account.DeletedAt == 0) ?? throw Stale();

    private AgResult Result(string? message = null, string? content = null) =>
        new(Store(items => items.Select(item => item.Account).OrderByDescending(a => a.Current).ToArray()),
            message, content, FindCli() != null);

    public Task<AgResult> ExecuteAsync(string action, Guid[]? ids = null, string? text = null, CancellationToken ct = default)
        => Task.Run(async () => {
            try { return await ExecuteCore(action, ids?.Distinct().ToArray() ?? [], text, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (AgException) { throw; }
            catch (JsonException) { throw new AgException("JSON 格式不正确，请检查账号数据。"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                throw new AgException("无法读写 Antigravity 账号目录，请检查文件权限和可用空间。");
            }
            catch { throw new AgException("Antigravity 账号操作未完成，请检查数据后重试。"); }
        }, ct);

    private async Task<AgResult> ExecuteCore(string action, Guid[] ids, string? text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (action) {
            case "list": return Result();
            case "syncActive" when ids.Length == 0 && text == null:
                SyncActive(ct);
                return Result();
            case "installCli" when ids.Length == 0 && text == null:
                SecureFiles.CreatePrivateDirectory(DirectoryPath);
                var binary = await AntigravityCliInstaller.InstallAsync(CliDirectory, ct, ReportProgress);
                SecureFiles.AtomicWrite(CliFile, Encoding.UTF8.GetBytes(binary));
                return Result("已安装并选用官方 Antigravity CLI，可查询官方额度。");
            case "cli":
                if (text == null || (text.Length > 0 && !ValidCli(text))) throw new AgException("请选择官方 agy 可执行文件。");
                SecureFiles.CreatePrivateDirectory(DirectoryPath);
                SecureFiles.AtomicWrite(CliFile, Encoding.UTF8.GetBytes(text));
                return Result(text.Length == 0 ? "已恢复自动检测。" : "已设置 Antigravity CLI 路径。");
            case "authorize" when ids.Length <= 1:
            case "local" when ids.Length == 0:
            case "import" when ids.Length == 0:
                return await Add(action, ids, text, ct);
            case "refresh":
                var selected = Store(list => list.Where(e => e.Account.DeletedAt == 0 && e.Login.RefreshToken.Length > 0 &&
                    (ids.Length == 0 || ids.Contains(e.Account.Id))).Select(e => e.Account.Id).ToArray());
                await RefreshAll(selected, ct);
                return Result();
            case "switch" or "authorizeSwitch" when ids.Length == 1 && text is null or "keep":
                return await Switch(ids[0], text == "keep", action == "authorizeSwitch", ct);
            case "export" when ids.Length > 0:
                return Result(content: Store(list => AntigravityExchange.Export(ids.Select(id => {
                    var item = Active(list, id);
                    return (item.Account, item.Login);
                }))));
            case "edit" or "delete" or "restore" or "purge" when ids.Length > 0:
                var edit = action == "edit" ? JsonNode.Parse(text ?? "") as JsonObject ?? throw Stale() : null;
                if (ids.Length != 1 && edit?.ContainsKey("sealedNotePassword") == true)
                    throw new AgException("密码只能为单个账号保存。");
                Store(list => {
                    foreach (var id in ids) {
                        var i = list.FindIndex(item => item.Account.Id == id);
                        if (i < 0 || (list[i].Account.DeletedAt != 0) != (action is "purge" or "restore")) throw Stale();
                        var entry = list[i];
                        if (action == "purge") { list.RemoveAt(i); continue; }
                        if (action == "delete" && switchingId == id) throw new AgException("正在切换此账号，请稍后再移入回收站。");
                        list[i] = entry with { Account = action switch {
                            "delete" => entry.Account with { DeletedAt = Now, Current = false },
                            "restore" => entry.Account with { DeletedAt = 0 },
                            _ => AntigravityExchange.Edit(entry.Account, edit!)
                        }};
                    }
                    return true;
                }, true);
                return Result();
            default: throw new AgException("请先选择要操作的账号。");
        }
    }

    private async Task<AgResult> Add(string action, Guid[] ids, string? text, CancellationToken ct)
    {
        var target = ids.Length == 1 ? Store(items => Active(items, ids[0])) : null;
        AgException? authorizationChallenge = null;
        async Task<AgCredential> Authorize() {
            ReportProgress("正在准备 Google 授权…");
            try { return await network.AuthorizeAsync(ct); }
            catch (AgException ex) when (ex.RequiresVerification && ex.Updated is { AccessToken.Length: > 0 }) {
                authorizationChallenge = ex;
                return ex.Updated;
            }
        }
        AntigravityExchange.Input[] rows = action switch {
            "import" => AntigravityExchange.Parse(text),
            "local" => [new(await desktop.ReadLocalAsync(ct))],
            _ => [new(await Authorize())]
        };
        // The desktop format and plain-text imports omit the issuing client.
        // Restore the binding only for an exact, already known refresh grant.
        if (action != "authorize" && rows.Any(r => !r.Pending && r.Login.OAuthClientId == null)) {
            var issuers = Store(list => list.Where(e => e.Login.OAuthClientId != null && e.Login.RefreshToken.Length > 0)
                .GroupBy(e => e.Login.RefreshToken, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Login.OAuthClientId, StringComparer.Ordinal));
            for (var i = 0; i < rows.Length; ++i) {
                var login = rows[i].Login;
                if (login.OAuthClientId == null && issuers.TryGetValue(login.RefreshToken, out var issuer))
                    rows[i] = rows[i] with { Login = login with { OAuthClientId = issuer } };
            }
        }
        var saved = new HashSet<Guid>();
        int failed = 0;
        string? failure = null;
        foreach (var row in rows) {
            ct.ThrowIfCancellationRequested();
            AgCredential login;
            AgException? verification = authorizationChallenge;
            try {
                try {
                    login = action == "authorize" || row.Pending ? row.Login : await network.ValidateAsync(row.Login, ct);
                } catch (AgException ex) when (ex.RequiresVerification && ex.Updated is { AccessToken.Length: > 0 }) {
                    login = ex.Updated;
                    verification = ex;
                }
                if (!AntigravityExchange.EmailValid(login.Email) || (!row.Pending && string.IsNullOrWhiteSpace(login.RefreshToken)))
                    throw new AgException("未获取到有效登录，请重新授权。");
                if (row.Login.Email.Length > 0 && !Same(row.Login.Email, login.Email) ||
                    target != null && !Same(target.Account.Email, login.Email))
                    throw new AgException("登录邮箱与目标账号不一致，已保留原账号。");
            } catch (AgException ex) when (rows.Length > 1) {
                failure ??= ex.Message;
                failed++;
                continue;
            }
            ct.ThrowIfCancellationRequested();
            var id = Store(list => {
                var index = list.FindIndex(item => Same(item.Account.Email, login.Email));
                var old = index < 0 ? null : list[index].Account;
                if (target != null && (old?.Id != target.Account.Id || old.DeletedAt != 0)) throw Stale();
                if (old != null && switchingId == old.Id) throw new AgException("账号正在切换，请稍后再添加。");
                if (row.Pending && old != null && list[index].Login.RefreshToken.Length > 0) {
                    list[index] = list[index] with { Account = old with { DeletedAt = 0 } };
                    return old.Id;
                }
                var account = old ?? new AgAccount(Guid.NewGuid(), login.Email, "", "", [], 0, false,
                    row.Note, row.Tags ?? [], row.Group, 0, "", false, 0);
                var updated = new Entry(account with {
                    Email = login.Email, Name = login.Name ?? account.Name, DeletedAt = 0,
                    NeedsAuth = row.Pending,
                    Plan = verification?.Plan ?? account.Plan,
                    RequiresVerification = verification != null, VerificationUrl = VerificationLink(verification?.VerificationUrl, login.Email),
                    Error = row.Pending ? PendingError : verification?.Message ?? ""
                }, login);
                if (index < 0) list.Add(updated); else list[index] = updated;
                return account.Id;
            }, true);
            if (verification != null) saved.Remove(id);
            else if (!row.Pending) saved.Add(id);
        }
        if (failed == rows.Length) throw new AgException(failure!);
        // A completed login must not depend on a second network request. Both
        // clients schedule the targeted quota read using their normal refresh UI.
        return Result(action == "import" ? $"已处理 {rows.Length - failed} 条记录。" +
            (failed > 0 ? $"另有 {failed} 条未导入。{failure}" : "") : "账号已保存。")
            with { RefreshIds = saved.Count == 0 ? null : saved.ToArray() };
    }

    // Like Cockpit antigravity_active_sync, prefer exact matches, and never
    // let a passive observation import, reauthorize or replace a stored login.
    private static string? ActiveEmail(AgCredential observed)
    {
        if (AntigravityExchange.EmailValid(observed.Email)) return observed.Email;
        if (observed.IdToken?.Split('.') is not [_, var payload, _]) return null;
        try {
            payload = payload.Replace('-', '+').Replace('_', '/');
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length+3)/4*4,'=')));
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("email_verified",out var verified) &&
                verified.ValueKind == JsonValueKind.True && root.TryGetProperty("email",out var email) &&
                email.ValueKind == JsonValueKind.String && AntigravityExchange.EmailValid(email.GetString()!))
                return email.GetString();
        } catch (Exception ex) when (ex is JsonException or FormatException) { }
        return null;
    }

    private void SyncActive(CancellationToken ct)
    {
        long revision;
        lock (storage) {
            if (switching.CurrentCount == 0 || !Load().Any(e => e.Account.DeletedAt == 0 && e.Login.RefreshToken.Length > 0)) return;
            revision = catalogRevision;
        }
        try {
            if (desktop.ObserveActive() is not { } live || string.IsNullOrWhiteSpace(live.RefreshToken)) return;
            var email = ActiveEmail(live);
            var match = Store(list => {
                var eligible = list.Where(e => e.Account.DeletedAt == 0 && e.Login.RefreshToken.Length > 0).ToArray();
                var exact = eligible.Where(e => e.Login.RefreshToken == live.RefreshToken).ToArray();
                var matches = (exact.Length == 0 ? eligible : exact)
                    .Where(e => email == null ? exact.Length == 1 : Same(e.Account.Email,email)).ToArray();
                return matches is [var entry] && !entry.Account.Current ? entry : null;
            });
            if (match == null || ct.IsCancellationRequested || desktop.ObserveActive() != live) return;
            lock (storage) {
                if (revision != catalogRevision || switching.CurrentCount == 0) return;
                Store(list => {
                    var i = list.FindIndex(e => e.Account.Id == match.Account.Id && e.Account.DeletedAt == 0 && e.Login == match.Login);
                    if (i < 0) throw Stale();
                    ClearCurrent(list);
                    list[i] = list[i] with { Account = list[i].Account with { Current = true } };
                    return true;
                }, true);
            }
        } catch (Exception ex) when (ex is AgException or IOException or UnauthorizedAccessException) {
            // Locked keychain, signed out, unknown account or transient client write: try again later.
        }
    }

    private static void ClearCurrent(List<Entry> list)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].Account.Current) list[i] = list[i] with { Account = list[i].Account with { Current = false } };
    }

    private Task RefreshAll(IEnumerable<Guid> ids, CancellationToken ct) =>
        Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (id, token) => {
                var gate = requests.GetOrAdd(id, _ => new(1, 1));
                await gate.WaitAsync(token);
                try {
                    var start = Store(items => items.Find(e => e.Account.Id == id && e.Account.DeletedAt == 0));
                    if (start == null || start.Login.RefreshToken.Length == 0) return;
                    try {
                        var fresh = await network.RefreshAsync(start.Login, token);
                        Update(start, fresh.Credential, account => account with {
                            UpdatedAt = Now,
                            Quotas = fresh.QuotaSummaryStale ? account.Quotas.Where(q => q.Window.Length > 0).ToArray() : fresh.Quotas,
                            ModelQuotas = fresh.ModelQuotas ?? account.ModelQuotas,
                            QuotaSummaryStale = fresh.QuotaSummaryStale, Plan = fresh.Plan ?? account.Plan,
                            Error = "", NeedsAuth = false, RequiresVerification = false, VerificationUrl = null
                        });
                    } catch (AgCancellationException ex) {
                        Update(start, ex.Updated, account => account);
                        throw;
                    } catch (AgException ex) { RecordError(start, ex); }
                } finally { gate.Release(); }
            });

    internal static string? VerificationLink(string? raw, string email)
    {
        if (AntigravityNetwork.GoogleLink(raw) is not { } uri) return null;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        query["authuser"] = email;
        if (string.IsNullOrWhiteSpace(query["login_hint"])) query["login_hint"] = email;
        if (string.IsNullOrWhiteSpace(query["Email"])) query["Email"] = email;
        return new UriBuilder(uri) { Query = query.ToString() }.Uri.AbsoluteUri;
    }

    private void RecordError(Entry start, AgException ex) => Update(start, ex.Updated ?? start.Login, account => {
        var verify = ex.RequiresVerification || (!ex.NeedsAuth && account.RequiresVerification);
        return account with {
            Plan = ex.Plan ?? account.Plan,
            Error = ex.Message, NeedsAuth = !verify && (ex.NeedsAuth || account.NeedsAuth),
            RequiresVerification = verify,
            VerificationUrl = verify ? VerificationLink(ex.VerificationUrl, account.Email) ?? account.VerificationUrl : null
        };
    });

    private void Update(Entry start, AgCredential login, Func<AgAccount, AgAccount> transform)
    {
        if (!Same(start.Account.Email, login.Email)) throw new AgException("登录邮箱不一致，请重新授权。");
        Store(list => {
            var index = list.FindIndex(e => e.Account.Id == start.Account.Id && e.Account.DeletedAt == 0 && e.Login == start.Login);
            if (index >= 0) list[index] = new(transform(list[index].Account), login);
            return true;
        }, true);
    }

    private async Task<AgResult> Switch(Guid id, bool keep, bool authorize, CancellationToken ct)
    {
        if (!await switching.WaitAsync(0, ct)) throw new AgException("正在切换 Antigravity，请稍候。");
        var gate = requests.GetOrAdd(id, _ => new(1, 1));
        try {
            if (authorize) {
                var prior = Store(items => Active(items, id));
                if (prior.Account.RequiresVerification) throw new AgException("请先完成网页验证并刷新额度。");
                var result = await Add("authorize", [id], null, ct);
                ct.ThrowIfCancellationRequested();
                if (result.RefreshIds is not [var saved] || saved != id)
                    return result with { Message = "登录已更新，请先完成网页验证，尚未切换账号。" };
                ReportProgress("授权完成，正在继续切换 Antigravity…");
            }
            await gate.WaitAsync(ct);
            try {
                var start = Store(items => {
                    var entry = Active(items, id);
                    if (entry.Account.RequiresVerification) throw new AgException("请先完成网页验证并刷新额度。");
                    if (entry.Account.NeedsAuth || entry.Login.RefreshToken.Length == 0) throw new AgException("请先重新授权。", true);
                    switchingId = id;
                    return entry;
                });
                AgCredential login;
                try { login = await network.ValidateAsync(start.Login, ct); }
                catch (AgCancellationException ex) { Update(start, ex.Updated, account => account); throw; }
                catch (AgException ex) { RecordError(start, ex); throw; }
                Update(start, login, a => a);
                string? warning = null;
                try {
                    ct.ThrowIfCancellationRequested();
                    if (keep) await desktop.SwitchKeepingWindowsAsync(login, ct);
                    else await desktop.SwitchAsync(login, ct);
                }
                catch (AgException ex) when (ex.Updated == login) { warning = ex.Message; }
                Store(items => {
                    var current = Active(items, id);
                    ClearCurrent(items);
                    items[items.FindIndex(item => item.Account.Id == id)] = current with {
                        Account = current.Account with { Current = true, LastUsed = Now }
                    };
                    return true;
                }, true);
                return Result(warning ?? (desktop is AntigravityDesktop { FileLoginOnly: true }
                    ? "已用独立登录启动。下次请从切换器打开 Antigravity，直接打开可能使用原账号。"
                    : "已切换 Antigravity 账号。")) with { RefreshIds = authorize ? [id] : null };
            } finally { lock (storage) switchingId = null; gate.Release(); }
        } finally { switching.Release(); }
    }
}
