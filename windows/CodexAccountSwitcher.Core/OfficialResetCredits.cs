using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed record BankedCredit(string Id, string Status, string ResetType, DateTimeOffset? ExpiresAt, DateTimeOffset? GrantedAt = null);
public sealed record ResetCreditSnapshot(int? AvailableCount, DateTimeOffset? EarliestExpiry, BankedCredit[]? Credits = null, string? PendingCardId = null)
{
    internal bool ReliableDetails { get; init; } = true;
    public static BankedCredit[] Selectable(IEnumerable<BankedCredit>? cards, DateTimeOffset now) =>
        (cards ?? []).Where(c => c.Status == "available" && c.ResetType == "codexRateLimits" && (c.ExpiresAt == null || c.ExpiresAt > now))
            .OrderBy(c => c.ExpiresAt ?? DateTimeOffset.MaxValue).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
}

public interface IResetCreditService
{
    Task<ResetCreditSnapshot> ReadAsync(LoginCredential credential, CancellationToken ct);
    Task ConsumeAsync(LoginCredential credential, string? selectedCardId, CancellationToken ct);
}

public sealed class ResetCreditException(string message, bool outcomeUncertain = false, int? availableCount = null) : IOException(message)
{
    public bool OutcomeUncertain { get; } = outcomeUncertain;
    public int? AvailableCount { get; } = availableCount;
}

// Independently implemented Windows adapter for the authenticated account endpoint.
// Never automatically retry a POST. Explicit retries of an unresolved card reuse its original request ID.
public sealed class OfficialResetCredits : IResetCreditService, IDisposable
{
    private const string Endpoint = "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits";
    private readonly HttpClient http;
    private readonly Func<DateTimeOffset> now;
    private readonly string? dataPath;
    public OfficialResetCredits(HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null, string? dataPath = null)
    {
        http = new HttpClient(handler ?? WindowsHttp.Handler()) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1024 * 1024 };
        this.dataPath = dataPath;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, LoginCredential credential)
    {
        var request = new HttpRequestMessage(method, url);
        try {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.AccessToken);
            request.Headers.Add("ChatGPT-Account-Id", credential.AccountID);
            request.Headers.Accept.ParseAdd("application/json");
            return request;
        } catch (Exception ex) when (ex is FormatException or ArgumentException) {
            request.Dispose(); throw new ResetCreditException("登录凭据格式无效，请重新授权或导入有效凭据。");
        }
    }

    public async Task<ResetCreditSnapshot> ReadAsync(LoginCredential credential, CancellationToken ct)
    {
        using var journal = await ResetJournal.OpenAsync(dataPath, credential, ct);
        var latest = await FetchAsync(credential, ct);
        journal.Reconcile(latest, now());
        if (journal.Pending is { Confirmed: true })
            throw new ResetCreditException("重置已成功，正在等待服务端更新卡片明细，请稍后刷新。", outcomeUncertain: true);
        return latest with { PendingCardId = journal.Pending?.Card };
    }

    private async Task<ResetCreditSnapshot> FetchAsync(LoginCredential credential, CancellationToken ct)
    {
        try {
            using var request = Request(HttpMethod.Get, Endpoint, credential);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw HttpFailure(response.StatusCode, consuming: false);
            return Parse(await response.Content.ReadAsStringAsync(ct), now());
        } catch (ResetCreditException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or FormatException or IOException or InvalidOperationException) {
            throw new ResetCreditException("读取重置次数失败，请检查网络或重新授权后重试。");
        }
    }

    public Task ConsumeAsync(LoginCredential credential, string? selectedCardId, CancellationToken ct)
        => RedeemAsync(credential, selectedCardId, null, ct);

    internal async Task RedeemAsync(LoginCredential credential, string? selectedCardId, string? automaticRequestId, CancellationToken ct)
    {
        using var journal = await ResetJournal.OpenAsync(dataPath, credential, ct);
        var available = await FetchAsync(credential, ct);
        journal.Reconcile(available, now());
        var pending = journal.Pending;
        if (pending != null && (pending.Confirmed || automaticRequestId != null || pending.Card != selectedCardId))
            throw new ResetCreditException("上次重置结果待确认，请刷新后核对原卡，暂不能使用其他重置卡。", outcomeUncertain: true);
        if (available.AvailableCount is not > 0)
            throw new ResetCreditException(available.AvailableCount == 0 ? "没有可用的重置次数。" : "无法确认可用重置次数，未执行重置。请先刷新。", availableCount: available.AvailableCount);
        if (!available.ReliableDetails || available.Credits?.Length != available.AvailableCount)
            throw new ResetCreditException("重置卡明细缺失或不一致，未执行重置。请刷新后核对。");
        var choices = ResetCreditSnapshot.Selectable(available.Credits, now());
        var card = selectedCardId == null && automaticRequestId == null ? choices.FirstOrDefault() : choices.SingleOrDefault(c => c.Id == selectedCardId);
        if (card == null || automaticRequestId != null && card.ExpiresAt == null)
            throw new ResetCreditException("没有找到可核对的重置卡，未执行重置。请刷新后重新选择。");
        var requestId = pending?.Request ?? automaticRequestId ?? Guid.NewGuid().ToString("D");
        if (!Guid.TryParse(requestId, out _)) throw new ResetCreditException("重置请求编号无效，未使用重置卡。");
        ct.ThrowIfCancellationRequested();
        using var request = Request(HttpMethod.Post, Endpoint + "/consume", credential);
        request.Content = new StringContent(JsonSerializer.Serialize(new { redeem_request_id = requestId, credit_id = card.Id }), Encoding.UTF8, "application/json");
        journal.Save(new(card.Id, requestId, card.ExpiresAt));
        try {
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw HttpFailure(response.StatusCode, consuming: true, body);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var code = Property(root, "code")?.GetString();
            if (code == "nothing_to_reset") throw new ResetCreditException("当前额度无需重置，未使用重置卡。");
            if (code == "no_credit") throw new ResetCreditException("没有可用的重置卡，请刷新后核对。", availableCount: 0);
            if (code is not ("reset" or "already_redeemed")) throw new JsonException();
            var receipt = Property(root, "credit");
            foreach (var actual in new[] { receipt == null ? null : Property(receipt.Value, "id"), Property(root, "credit_id") })
                if (actual != null && actual.Value.GetString() != card.Id)
                    throw new ResetCreditException("服务端回执与所选重置卡不一致，已暂停用卡。请刷新核对，勿重复重置。", outcomeUncertain: true);
            // Keep success durable until a fresh list reflects consumption.
            journal.Save(new(card.Id, requestId, card.ExpiresAt, Confirmed: true));
        } catch (ResetCreditException ex) {
            if (!ex.OutcomeUncertain && pending == null) journal.Clear();
            throw;
        } catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) {
            throw new ResetCreditException("重置结果尚未确认，已停止重试。请先刷新次数和额度核对，勿重复重置。", outcomeUncertain: true);
        }
    }

    private static ResetCreditException HttpFailure(HttpStatusCode status, bool consuming, string? body = null)
    {
        var code = (int)status;
        if (status == HttpStatusCode.Unauthorized) return new("登录凭据失效（401），请重新授权或导入有效凭据。");
        if (consuming && code is not (400 or 404 or 422)) {
            if (status == HttpStatusCode.Conflict) {
                try {
                    using var doc = JsonDocument.Parse(body ?? "");
                    if (Property(doc.RootElement, "code")?.GetString() is "selected_credit_unavailable" or "credit_unavailable" or "credit_expired"
                        or "credit_not_available" or "credit_not_found" or "invalid_credit" or "credit_already_used" or "credit_already_consumed" or "no_credit")
                        return new("所选重置卡已不可用，未改用其他卡。请刷新后核对。");
                } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
            }
            return new($"重置结果尚未确认（HTTP {code}），已停止重试。请先刷新次数和额度核对，勿重复重置。", outcomeUncertain: true);
        }
        return new($"{(consuming ? "重置请求" : "读取重置次数")}未完成（HTTP {code}），请检查账号状态或稍后重试。");
    }

    public static ResetCreditSnapshot Parse(string json, DateTimeOffset now)
    {
        try {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) throw new FormatException();
            var data = Property(root, "data");
            var countValue = Property(root, "available_count", "availableCount") ?? (data is { } wrapped ? Property(wrapped, "available_count", "availableCount") : null);
            int? count = countValue is { } counter && TryNonnegativeCount(counter, out var parsed) ? parsed : null;
            JsonElement? records = root.ValueKind == JsonValueKind.Array ? root : Property(root, "credits");
            records ??= data is { ValueKind: JsonValueKind.Array } ? data : data is { } nested ? Property(nested, "credits") : null;
            DateTimeOffset? earliest = null;
            var banked = new List<BankedCredit>();
            var seen = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var reliable = records is { ValueKind: JsonValueKind.Array };
            if (Property(root, "credits") is { } outer && data is { } inner && Property(inner, "credits") is { } nestedList &&
                !JsonElement.DeepEquals(outer, nestedList)) reliable = false;
            if (records is { ValueKind: JsonValueKind.Array } entries) {
                var derived = 0; var complete = true;
                foreach (var entry in entries.EnumerateArray()) {
                    if (entry.ValueKind != JsonValueKind.Object) { complete = false; continue; }
                    var id = Property(entry, "id", "credit_id", "creditId");
                    var key = id is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
                    if (key != null) {
                        if (seen.TryGetValue(key, out var prior)) {
                            if (!JsonElement.DeepEquals(prior, entry)) reliable = false;
                            continue;
                        }
                        seen.Add(key, entry);
                    }
                    var expiry = Timestamp(Property(entry, "expires_at", "expire_at", "expiresAt"));
                    var statusField = Property(entry, "status", "state");
                    var status = statusField is { ValueKind: JsonValueKind.String } statusText ? statusText.GetString()?.Trim().ToLowerInvariant() : null;
                    foreach (var pair in entry.EnumerateObject()) {
                        if (pair.Name is "id" or "credit_id" or "creditId" && (pair.Value.ValueKind != JsonValueKind.String || pair.Value.GetString() != key)) reliable = false;
                        if (pair.Name is "status" or "state" && (pair.Value.ValueKind != JsonValueKind.String || pair.Value.GetString()?.Trim().ToLowerInvariant() != status)) reliable = false;
                        if (pair.Name is "expires_at" or "expire_at" or "expiresAt" && (pair.Value.ValueKind == JsonValueKind.Null ? expiry != null : Timestamp(pair.Value) is not { } date || date != expiry)) reliable = false;
                    }
                    if (expiry <= now || Property(entry, "redeemed_at", "used_at", "consumed_at", "redeemedAt") != null ||
                        status is "used" or "consumed" or "redeemed" or "expired" or "revoked") continue;
                    var recognizable = expiry != null || Property(entry, "id", "credit_id", "creditId") != null || status != null;
                    if (!recognizable || status is not (null or "available" or "active" or "unredeemed")) { complete = false; continue; }
                    derived++;
                    if (status != "available" || string.IsNullOrWhiteSpace(key) || key != key.Trim() || key.Length > 512) reliable = false;
                    var type = Property(entry, "type", "reset_type", "resetType");
                    var resetType = type is { ValueKind: JsonValueKind.String } knownType ? knownType.GetString()! : "codexRateLimits";
                    if (resetType is "rate_limit_reset" or "codex_rate_limits") resetType = "codexRateLimits";
                    if (id is { ValueKind: JsonValueKind.String } identifier && !string.IsNullOrWhiteSpace(identifier.GetString()))
                        banked.Add(new(identifier.GetString()!, "available", resetType, expiry,
                            Timestamp(Property(entry, "granted_at", "created_at", "grantedAt"))));
                    if (expiry != null && (earliest == null || expiry < earliest)) earliest = expiry;
                }
                if (count == null && complete) count = derived;
                reliable &= complete && count == derived && derived == banked.Count && (countValue == null || TryNonnegativeCount(countValue.Value, out _));
            }
            if (count == 0) { earliest = null; banked.Clear(); }
            return new(count, earliest, reliable ? banked.ToArray() : count == 0 ? [] : null) { ReliableDetails = reliable };
        } catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentOutOfRangeException) {
            throw new ResetCreditException("重置次数响应格式无法识别，未将未知次数显示为 0。");
        }
    }

    private static JsonElement? Property(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names) if (value.TryGetProperty(name, out var property) && property.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return property;
        return null;
    }
    private static bool TryNonnegativeCount(JsonElement value, out int count)
    {
        count = -1;
        return (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count) ||
            value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out count)) && count >= 0;
    }
    private static DateTimeOffset? Timestamp(JsonElement? value)
    {
        if (value is not { } timestamp) return null;
        long epoch;
        if (timestamp.ValueKind == JsonValueKind.Number && timestamp.TryGetInt64(out epoch) ||
            timestamp.ValueKind == JsonValueKind.String && long.TryParse(timestamp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out epoch)) {
            try { return epoch > 999999999999 ? DateTimeOffset.FromUnixTimeMilliseconds(epoch) : DateTimeOffset.FromUnixTimeSeconds(epoch); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        return timestamp.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(timestamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    }
    public void Dispose() => http.Dispose();
}
