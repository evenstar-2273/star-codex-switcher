using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CodexAccountSwitcher.Core;

internal static class AntigravityExchange
{
    internal sealed record Input(AgCredential Login, string Note = "", string[]? Tags = null, string Group = "", bool Pending = false);
    private static readonly JsonSerializerOptions ExportOptions = new() {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // Cockpit exports a flat array. Never include access tokens, unrelated Google data or local paths.
    internal static string Export(IEnumerable<(AgAccount Account, AgCredential Credential)> items) =>
        JsonSerializer.Serialize(items.Select(item => new {
            email = item.Account.Email,
            refresh_token = EmptyToNull(item.Credential.RefreshToken),
            oauth_client_id = item.Credential.OAuthClientId,
            pending_oauth = item.Credential.RefreshToken.Length == 0 ? (bool?)true : null,
            tags = item.Account.Tags.Length > 0 ? item.Account.Tags : null,
            notes = EmptyToNull(item.Account.Note),
            group = EmptyToNull(item.Account.Group)
        }), ExportOptions);

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;
    private static string Field(JsonObject? obj, string key, int max = 32768)
    {
        if (obj?[key] is not { } node) return "";
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || text.Length > max)
            throw Invalid();
        return text.Trim();
    }

    private static string[] Tags(JsonObject obj)
    {
        if (obj["tags"] is null) return [];
        if (obj["tags"] is not JsonArray array || array.Count > 50) throw Invalid();
        return array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var tag) && tag.Length <= 64
            ? tag.Trim() : throw Invalid()).Where(t => t.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Only the local editor can set this field. It is not a Google credential and
    // is deliberately absent from both the import schema and the export projection.
    private static string? EditedPassword(AgAccount account, JsonObject changes)
    {
        if (!changes.ContainsKey("sealedNotePassword")) return account.SealedNotePassword;
        if (changes["sealedNotePassword"] == null || !changes.ContainsKey("note")) throw Invalid();
        var value = Field(changes, "sealedNotePassword", 16384);
        if (value.Length == 0) return null;
        if (value.Length < 45 || !(value.StartsWith("win1:", StringComparison.Ordinal) ||
            value.StartsWith("mac1:", StringComparison.Ordinal)) ||
            !System.Buffers.Text.Base64.IsValid(value.AsSpan(5))) throw Invalid();
        return value;
    }

    internal static AgAccount Edit(AgAccount account, JsonObject changes) => account with {
        Note = changes.ContainsKey("note") ? Field(changes, "note", 1000) : account.Note,
        SealedNotePassword = EditedPassword(account, changes),
        Group = changes.ContainsKey("group") ? Field(changes, "group", 64) : account.Group,
        Tags = changes.ContainsKey("tags") ? Tags(changes) : account.Tags
    };

    internal static bool EmailValid(string email) =>
        email.Length <= 320 && MailAddress.TryCreate(email, out var mail) && mail.Address == email;

    private static AgException Invalid() => new("账号数据格式有误，请检查邮箱、刷新令牌、备注和标签。");

    internal static Input[] Parse(string? raw)
    {
        var text = raw?.Trim().TrimStart('\uFEFF').Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 4_194_304) throw Invalid();
        if (text[0] is not ('[' or '{' or '"')) {
            var rows = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (rows.Length is < 1 or > 500) throw Invalid();
            return rows.Select(FromLine).ToArray();
        }
        var root = JsonNode.Parse(text);
        if (root is JsonObject wrapper && wrapper["accounts"] is JsonArray accounts) root = accounts;
        if (root is JsonArray array) {
            if (array.Count is < 1 or > 500) throw Invalid();
            return array.Select(FromNode).ToArray();
        }
        return [FromNode(root)];
    }

    private static Input FromLine(string line)
    {
        if (EmailValid(line)) return new(new(line, "", ""), Pending: true);
        if (line.Length is < 10 or > 32768 || line.Any(char.IsWhiteSpace) || !line.StartsWith("1/", StringComparison.Ordinal))
            throw Invalid();
        return new(new("", "", line));
    }

    private static Input FromNode(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var line)) return FromLine(line.Trim());
        if (node is not JsonObject obj) throw Invalid();
        var token = obj["token"] as JsonObject ?? obj;
        var email = Field(obj, "email", 320);
        if (email.Length == 0) email = Field(token, "email", 320);
        if (email.Length > 0 && !EmailValid(email)) throw Invalid();
        var refresh = Field(token, "refresh_token");
        var pending = refresh.Length == 0 && email.Length > 0 && obj["pending_oauth"]?.GetValue<bool>() == true;
        if (!pending && refresh.Length == 0) throw Invalid();
        // Untrusted imports can mix unrelated tokens. Derive identity from the refresh grant only.
        var client = Field(obj, "oauth_client_id", 256);
        var nestedClient = Field(token, "oauth_client_id", 256);
        if (client.Length > 0 && nestedClient.Length > 0 && client != nestedClient) throw Invalid();
        var input = new AgCredential(email, "", refresh, OAuthClientId: EmptyToNull(client.Length > 0 ? client : nestedClient));
        return new(input, Field(obj, "notes", 1000), Tags(obj), Field(obj, "group", 64), pending);
    }
}
