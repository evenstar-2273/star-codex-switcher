using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using static CodexAccountSwitcher.Core.ProjectAccountState;

namespace CodexAccountSwitcher.Core;

// Desktop v1 settings take precedence over the stale JSON left after migration.
// Keep an undo journal only for changed cells, never replace the database.
internal sealed class DesktopSidebar(string path, CancellationToken cancellation) : IDisposable
{
    private const string Order = "unified-sidebar-project-order-v1", Project = "codex:project:",
        Expanded = "sidebar-project-expanded-v1-codex:", ListExpanded = "sidebar-project-list-expanded-v1",
        Pins = "unified-sidebar-pinned-order-v1", ThreadOrder = "app-server-pinned-thread-order-v1",
        Scope = "electron-owner-atoms:", Renderer = "electron-renderer-content-owner";
    private readonly List<(string Scope, string Key, string? Old, string? New)> edits = [];
    private ProfileSqlite? db;
    private bool committed;
    internal bool Changed => edits.Count != 0;
    private ProfileSqlite Open(CancellationToken token) => new(path, true, token, Stopwatch.StartNew(), Timeout.InfiniteTimeSpan);

    internal JsonObject Read()
    {
        db = Open(cancellation);
        db.Query("BEGIN IMMEDIATE");
        if (db.Query("PRAGMA user_version").Single()["user_version"] != "1" ||
            !db.Columns("settings").IsSupersetOf(["scope","key","value"]))
            throw new IOException("当前 Codex 侧栏数据库版本暂不支持，原始数据已保留。");
        var state = new JsonObject();
        foreach (var row in db.Query("SELECT key,value FROM settings WHERE scope='global'"))
            state.Add(row["key"]!, JsonNode.Parse(row["value"]!));
        return state;
    }

    internal static string[] MergeOrder(IEnumerable<string> from, string[] to, HashSet<string> local)
    {
        // Private/remote entries keep their destination slots.
        var items = new Queue<string>(from.Concat(to).Where(local.Contains).Distinct(StringComparer.Ordinal));
        var result = new List<string>();
        foreach (var item in to) {
            if (!local.Contains(item)) result.Add(item);
            else if (items.TryDequeue(out var value)) result.Add(value);
        }
        return result.Concat(items).ToArray();
    }

    private static string? Get(ProfileSqlite db, string scope, string key) =>
        db.Query("SELECT value FROM settings WHERE scope=?1 AND key=?2", scope, key).SingleOrDefault()?["value"];
    private static void Set(ProfileSqlite db, string scope, string key, string? value)
    {
        if (value == null) db.Query("DELETE FROM settings WHERE scope=?1 AND key=?2", scope, key);
        else db.Query("INSERT INTO settings(scope,key,value) VALUES(?1,?2,?3) ON CONFLICT(scope,key) DO UPDATE SET value=excluded.value", scope,key,value);
    }
    private void Plan(string scope, string key, string? value)
    {
        var old = Get(db!, scope, key);
        if (old != value) edits.Add((scope, key, old, value));
    }
    private static string[]? Values(string? raw)
    {
        if (raw == null) return [];
        try { var items = JsonSerializer.Deserialize<string[]>(raw); return items?.All(x => x != null) == true ? items : null; }
        catch (JsonException) { return null; }
    }
    internal void PlanLayout(JsonObject state, JsonObject after, string? next, ProfileSqlite? local)
    {
        foreach (var key in state.Select(p => p.Key).Union(after.Select(p => p.Key)))
            if (!JsonNode.DeepEquals(state[key], after[key]) || state.ContainsKey(key) != after.ContainsKey(key))
                Plan("global", key, after.ContainsKey(key) ? after[key]?.ToJsonString() ?? "null" : null);

        var active = String(state[Renderer]) ?? String(Object(state[Scopes])["owner"]);
        if (string.IsNullOrEmpty(active) || string.IsNullOrEmpty(next) || active == next || next == "signed-out") return;
        var source = Scope + active; var dest = Scope + next;
        var ids = Object(state["local-projects"]).Where(p => p.Value is JsonObject entry && !Cloud(entry)).Select(p => p.Key).ToHashSet();
        if (active != "signed-out" && ids.Count != 0) {
            if (Values(Get(db!, source, Order)) is { } from && Values(Get(db!, dest, Order)) is { } to) {
                var fallback = (state["project-order"] as JsonArray ?? []).Select(String).OfType<string>().Select(id => Project + id);
                var merged = MergeOrder(from.Concat(fallback), to, ids.Select(id => Project + id).ToHashSet());
                if (!merged.SequenceEqual(to)) Plan(dest, Order, JsonSerializer.Serialize(merged));
            }
            foreach (var key in ids.Select(id => Expanded + id).Append(ListExpanded)) {
                var value = Get(db!, source, key);
                if (value is "true" or "false" or "null" or null) Plan(dest, key, value);
            }
        }
        // Never resurrect a deliberate unpin. Only the live local Pinned section is authoritative.
        if (local == null || Get(db!, dest, Pins) != null || Get(db!, dest, ThreadOrder) != null ||
            !local.Columns("threads").IsSupersetOf(["id","archived","thread_section_id","section_position"]) ||
            !local.Columns("thread_sections").IsSupersetOf(["id","name"])) return;
        var hosts = Object(state[Hosts]);
        var pinned = local.Query("SELECT id FROM threads WHERE archived=0 AND thread_section_id=(SELECT min(id) FROM thread_sections WHERE name='Pinned' HAVING count(*)=1) ORDER BY section_position,id")
            .Select(r => r["id"]).OfType<string>().Where(id => String(hosts[id]) == "local").ToArray();
        if (pinned.Length == 0) return;
        Plan(dest, ThreadOrder, JsonSerializer.Serialize(pinned));
        Plan(dest, Pins, JsonSerializer.Serialize(pinned.Select(id => "codex:thread:local:" + id)));
    }

    internal static void LegacyLayout(JsonObject source, JsonObject target, Dictionary<string,string> aliases, JsonObject globals)
    {
        if (aliases.Count == 0) return;
        if (Values(source[Order]?.ToJsonString()) is { } from && Values(target[Order]?.ToJsonString()) is { } to) {
            var preferred = from.Where(id => id.StartsWith(Project, StringComparison.Ordinal)).Select(id => id[Project.Length..])
                .Concat((globals["project-order"] as JsonArray ?? []).Select(String).OfType<string>())
                .Where(aliases.ContainsKey).Select(id => Project + aliases[id]);
            var merged = MergeOrder(preferred, to, aliases.Values.Select(id => Project + id).ToHashSet());
            if (!merged.SequenceEqual(to)) target[Order] = JsonSerializer.SerializeToNode(merged);
        }
        foreach (var (a,b) in aliases.Select(x => (Expanded + x.Key, Expanded + x.Value)).Append((ListExpanded,ListExpanded))) {
            if (!source.ContainsKey(a)) target.Remove(b);
            else if (source[a] == null || source[a]!.GetValueKind() is JsonValueKind.True or JsonValueKind.False) target[b] = source[a]?.DeepClone();
        }
    }

    internal void Commit()
    {
        foreach (var edit in edits) Set(db!, edit.Scope, edit.Key, edit.New);
        db!.Query("COMMIT"); committed = true;
    }
    internal void Restore()
    {
        if (!committed) { db?.Rollback(); return; }
        if (!Changed) return;
        using var conn = Open(CancellationToken.None);
        conn.Query("BEGIN IMMEDIATE");
        try {
            foreach (var edit in edits) {
                if (Get(conn, edit.Scope, edit.Key) != edit.New) throw new IOException("侧栏设置有更新，已停止覆盖。");
                Set(conn, edit.Scope, edit.Key, edit.Old);
            }
            conn.Query("COMMIT"); committed = false;
        } catch { conn.Rollback(); throw; }
    }
    public void Dispose() => db?.Dispose();
}
