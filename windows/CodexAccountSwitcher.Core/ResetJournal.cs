using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// A single authenticated balance is shared by manual redemption and the Swift
// scheduler. Both clients run in the same, single-instance application process.
internal sealed class ResetJournal : IDisposable
{
    internal sealed record Attempt(string Card, string Request, DateTimeOffset? Expiry, bool Confirmed = false);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    private readonly SemaphoreSlim gate;
    private readonly string? path;
    internal Attempt? Pending { get; private set; }

    private ResetJournal(SemaphoreSlim gate, string? path)
    {
        this.gate = gate;
        this.path = path;
        if (path == null) return;
        SecureFiles.RejectLinks(path);
        try {
            var entry = JsonSerializer.Deserialize<Attempt>(File.ReadAllBytes(path));
            if (entry == null || !Guid.TryParse(entry.Request, out _) || string.IsNullOrWhiteSpace(entry.Card)) throw new JsonException();
            Pending = entry;
        } catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static async Task<ResetJournal> OpenAsync(string? directory, LoginCredential login, CancellationToken ct)
    {
        var owner = ProjectAccountState.Owner(login) ?? Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { login.AccountID, login.Email.ToLowerInvariant() })));
        var path = directory == null ? null : Path.Combine(directory, "reset-pending-" + owner + ".json");
        var gate = Locks.GetOrAdd(path ?? owner, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return new(gate, path); }
        catch {
            gate.Release();
            throw new ResetCreditException("无法核对上次重置记录，已暂停用卡。请检查本地数据目录。", outcomeUncertain: true);
        }
    }

    internal void Save(Attempt entry)
    {
        if (path != null) SecureFiles.AtomicWrite(path, JsonSerializer.SerializeToUtf8Bytes(entry));
        Pending = entry;
    }

    internal void Reconcile(ResetCreditSnapshot latest, DateTimeOffset now)
    {
        if (Pending is not { } entry) return;
        // A count alone is insufficient. Require an authoritative list or expiry.
        if (entry.Expiry <= now || latest.ReliableDetails && latest.Credits is { } cards && latest.AvailableCount == cards.Length &&
            !cards.Any(c => c.Id == entry.Card)) Clear();
    }

    internal void Clear()
    {
        if (path != null && Pending != null) {
            SecureFiles.RejectLinks(path);
            File.Delete(path);
        }
        Pending = null;
    }

    public void Dispose() => gate.Release();
}
