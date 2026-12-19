using System.Globalization;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed partial class AntigravityNetwork
{
    private static JsonElement Field(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.String } value && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    private static IEnumerable<JsonElement> Items(JsonElement node, string key) =>
        Field(node, key) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : [];

    private static string? Plan(JsonElement root)
    {
        // allowedTiers contains offers and does not identify the user's active subscription.
        foreach (var tier in new[] { Field(root, "paidTier"), Field(root, "currentTier") }) {
            foreach (var key in new[] { "id", "clientExperienceTag", "name", "description" }) {
                if (Text(tier, key) is not { Length: <= 64 } value || value.Equals("unknown", StringComparison.OrdinalIgnoreCase)) continue;
                var name = value.ToLowerInvariant().Replace(' ', '-').Replace('_', '-');
                if (name.EndsWith("-tier", StringComparison.Ordinal)) name = name[..^5];
                if (name == "g1-ultra") return "ULTRA 20X";
                var parts = name.Split('-');
                if (parts.Contains("ultra")) return parts.Contains("lite") || parts.Contains("5x") ? "ULTRA 5X" :
                    parts.Contains("20x") ? "ULTRA 20X" : "ULTRA";
                if (parts.Contains("pro")) return parts.Contains("edu") ? "EDU PRO" : "PRO";
                if (parts.Any(p => p is "free" or "standard" or "legacy" or "unlicensed")) return "FREE";
                foreach (var label in new[] { "plus", "premium", "trial", "paygo", "enterprise", "business", "edu", "frontline", "googler", "aida" })
                    if (parts.Contains(label)) return label.ToUpperInvariant();
                if (key == "id" && value.Length <= 28) return value;
            }
        }
        return null;
    }

    private static int? Percent(JsonElement info)
    {
        var fraction = Field(info, "remainingFraction");
        if (fraction.ValueKind == JsonValueKind.Undefined) fraction = Field(info, "remaining_fraction");
        if (fraction.ValueKind != JsonValueKind.Number || !fraction.TryGetDecimal(out var number) || number is < 0 or > 1)
            return null;
        return (int)(number * 100);
    }

    private static long Reset(JsonElement info) =>
        DateTimeOffset.TryParse(Text(info, "resetTime") ?? Text(info, "reset_time"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? Math.Max(0, time.ToUnixTimeSeconds()) : 0;

    // agy usage --json and retrieveUserQuotaSummary report the same buckets with
    // different field names. Omitted or disabled windows are not zero balance.
    private static AgQuota[] ReadBuckets(JsonElement summary)
    {
        var result = new Dictionary<(string, string), AgQuota>();
        foreach (var group in Items(summary, "groups")) {
            foreach (var bucket in Items(group, "buckets")) {
                var id = (Text(bucket, "bucketId") ?? Text(bucket, "id"))?.ToLowerInvariant();
                if (id == null || Field(bucket, "disabled").ValueKind == JsonValueKind.True || Percent(bucket) is not { } percent) continue;
                var (model, window) = id switch {
                    "gemini-5h" or "gemini:5h" => ("Gemini", "5h"),
                    "gemini-weekly" or "gemini:weekly" => ("Gemini", "Weekly"),
                    "3p-5h" or "claude:5h" or "claude-5h" => ("Claude", "5h"),
                    "3p-weekly" or "claude:weekly" or "claude-weekly" => ("Claude", "Weekly"),
                    "gemini-carbon-wtu-weekly" or "carbon:weekly" => ("Gemini 4 Carbon", "Weekly"),
                    _ => (Text(group, "displayName") ?? Text(group, "name"), Text(bucket, "window"))
                };
                if (model == null || window == null) continue;
                if (window.Equals("weekly", StringComparison.OrdinalIgnoreCase)) window = "Weekly";
                result.TryAdd((model, window), new AgQuota(model, percent, Reset(bucket), window));
            }
        }
        return result.Values.OrderBy(q => q.Model switch { "Gemini" => 0, "Claude" => 1, _ => 2 })
            .ThenBy(q => q.Model, StringComparer.Ordinal).ThenBy(q => q.Window == "5h" ? 0 : 1).ToArray();
    }

    private static AgQuota[] ReadModels(JsonElement root)
    {
        static AgException InvalidModels() => new("Antigravity 模型额度数据格式不正确，请稍后刷新。");
        static void OptionalField(JsonElement node, string name, JsonValueKind expected)
        {
            var value = Field(node, name);
            if (value.ValueKind != expected && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                throw InvalidModels();
        }
        if (Field(root, "models") is not { ValueKind: JsonValueKind.Object } models) throw InvalidModels();
        var result = new List<AgQuota>();
        foreach (var entry in models.EnumerateObject()) {
            if (entry.Value.ValueKind != JsonValueKind.Object) throw InvalidModels();
            var info = Field(entry.Value, "quotaInfo");
            if (info.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined)) throw InvalidModels();
            OptionalField(entry.Value, "displayName", JsonValueKind.String);
            OptionalField(info, "remainingFraction", JsonValueKind.Number);
            OptionalField(info, "remaining_fraction", JsonValueKind.Number);
            OptionalField(info, "resetTime", JsonValueKind.String);
            OptionalField(info, "reset_time", JsonValueKind.String);
            var name = Text(entry.Value, "displayName") ?? entry.Name;
            var key = (name + " " + entry.Name).ToLowerInvariant();
            if (!key.Contains("gemini") && !key.Contains("claude") && !key.Contains("gpt")) continue;
            if (Percent(info) is { } percent) result.Add(new AgQuota(name, percent, Reset(info), "", entry.Name));
        }
        return result.ToArray();
    }
}
