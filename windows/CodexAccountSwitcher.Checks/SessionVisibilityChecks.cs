using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;

internal static class SessionVisibilityChecks
{
    private static int passed;
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); passed++; }
    internal static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "star-session-check-中文 空格-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try {
            var active = Path.Combine(root, "active"); var target = Path.Combine(root, "target"); Directory.CreateDirectory(active); Directory.CreateDirectory(target);
            var a = Credential("user-a", "workspace-a"); var b = Credential("user-b", "workspace-b");
            Check(ProjectAccountState.Owner(a) == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("[\"user-a\",\"workspace-a\"]"))), "Official owner must use access user/workspace hash");
            var aOwner = ProjectAccountState.Owner(a)!; var bOwner = ProjectAccountState.Owner(b)!;
            Check(ProjectAccountState.Owner(Credential("user-a", "workspace-b")) != aOwner && ProjectAccountState.Owner(Credential("user-b", "workspace-a")) != aOwner,
                "Different users and workspaces must never share renderer-owner keys");
            var host = "local:" + active;
            var state = JsonNode.Parse("""
                {"untouched":{"setting":42},"electron-persisted-atom-state":{"thread-sort-key":"recent","private-setting":"A"},
                 "local-projects":{"local-a":{"name":"工作项目","rootPaths":["D:\\Work"]},"cloud-a":{"name":"云端","rootPaths":["D:\\Cloud"],"chatGptBacking":{}}},
                 "project-order":["local-a","cloud-a"],"pinned-project-ids":["local-a"],"pinned-thread-ids":["main"],
                 "project-appearances":{"local-a":{"color":"purple","marker":"star"}},
                 "sidebar-project-thread-orders":{"local-a":{"threadIds":["main","child","missing"]}},
                 "thread-project-assignments":{"main":{"projectKind":"local","projectId":"local-a"}},
                 "thread-project-membership-host-ids":{"main":"local","remote":"ssh"},
                 "remote-projects":{"remote-a":{"secret":"keep-in-a"}}}
                """)!.AsObject();
            state[ProjectAccountState.Map] = new JsonObject { [host] = new JsonObject { ["local-a"] = "registry-project" } };
            state[ProjectAccountState.Scopes] = new JsonObject { ["owner"] = aOwner, ["inactive"] = new JsonObject {
                [bOwner] = new JsonObject { ["atoms"] = new JsonObject { ["private-setting"] = "B" }, ["globals"] = new JsonObject {
                    ["remote-projects"] = new JsonObject { ["remote-b"] = new JsonObject { ["secret"] = "keep-in-b" } },
                    ["local-projects"] = new JsonObject { ["cloud-b"] = new JsonObject { ["chatGptBacking"] = new JsonObject(), ["rootPaths"] = new JsonArray("D:\\Other") } }
                } }
            } };
            var backed = (JsonObject)state.DeepClone();
            backed["local-projects"]!["local-a"]!["private"] = "source-account";
            backed[ProjectAccountState.Assign]!["wrong-directory"] = new JsonObject { ["projectKind"] = "local", ["projectId"] = "local-a" };
            var marked = new ProjectAccountState.Project("registry-project", new JsonObject { ["codex.chatGptBacking"] = new JsonObject() }, [@"D:\Work"]);
            var backedThreads = new[] { new ProjectAccountState.Thread("main", marked.Id, @"D:\Work", true, null),
                new ProjectAccountState.Thread("inferred", marked.Id, @"D:\Work", true, null),
                new ProjectAccountState.Thread("wrong-directory", marked.Id, @"D:\Other", true, null) };
            var prepared = ProjectAccountState.Prepare(backed, bOwner, active, [marked], backedThreads);
            Check(prepared["local-projects"]?["local-a"]?["name"]?.GetValue<string>() == "工作项目" &&
                prepared[ProjectAccountState.Assign]?["main"]?["projectId"]?.GetValue<string>() == "local-a",
                "Local project with Desktop backing requires verified mapping, directory and explicit thread assignment.");
            Check(prepared[ProjectAccountState.Assign]?["inferred"] == null && prepared[ProjectAccountState.Assign]?["wrong-directory"] == null &&
                prepared["local-projects"]?["local-a"]?["private"] == null && prepared["project-appearances"]?["local-a"] == null,
                "No inferred threads, cross-account presentation or unrelated metadata for backed projects.");
            var repeated = ProjectAccountState.Prepare(prepared, bOwner, active, [marked], backedThreads);
            Check(JsonNode.DeepEquals(prepared["local-projects"], repeated["local-projects"]), "Repeated repair cannot duplicate a backed project.");
            backed.Remove(ProjectAccountState.Map);
            Check(ProjectAccountState.Prepare(backed, bOwner, active, [marked], backedThreads)["local-projects"]?["local-a"] == null,
                "Same folder without an exact mapping is insufficient.");
            var statePath = Path.Combine(active, ".codex-global-state.json");
            var original = JsonSerializer.SerializeToUtf8Bytes(state); File.WriteAllBytes(statePath, original);
            File.WriteAllText(statePath + ".bak", "PRESERVE-OFFICIAL-BACKUP");
            var dbPath = Path.Combine(active, "state_5.sqlite"); File.WriteAllBytes(dbPath, []);
            using (var db = Open(dbPath)) {
                db.Query("CREATE TABLE projects(id TEXT PRIMARY KEY,name TEXT,metadata TEXT)");
                db.Query("CREATE TABLE project_roots(project_id TEXT,path TEXT)");
                db.Query("INSERT INTO projects VALUES('registry-project','工作项目','{}')");
                db.Query("INSERT INTO project_roots VALUES('registry-project','D:\\Work')");
                db.Query("CREATE TABLE threads(id TEXT PRIMARY KEY,project_id TEXT,cwd TEXT,source TEXT,thread_source TEXT,has_user_event INTEGER,first_user_message TEXT,preview TEXT,model_provider TEXT,archived INTEGER,rollout_path TEXT,updated_at INTEGER)");
                foreach (var (id, source, archived) in new[] { ("main", "cli", "0"), ("child", "subagent", "0"), ("archived", "cli", "1"), ("remote", "cli", "0") })
                    db.Query("INSERT INTO threads VALUES(?1,'registry-project',?2,?3,'',0,'hello','','old-provider',?4,?5,1730000000)", id, @"\\?\D:\Work", source, archived, Path.Combine(active, "sessions", id + ".jsonl"));
            }
            Directory.CreateDirectory(Path.Combine(active, "sessions"));
            var rollout = Path.Combine(active, "sessions", "main.jsonl");
            var contents = "{\"type\":\"session_meta\",\"payload\":{\"id\":\"main\",\"source\":\"cli\"}}\n{\"type\":\"message\",\"content\":\"DO NOT EDIT\"}\n";
            File.WriteAllText(rollout, contents); var originalTime = File.GetLastWriteTimeUtc(rollout);
            var index = Path.Combine(active, "session_index.jsonl"); File.WriteAllText(index, "PRESERVE-INDEX");
            File.WriteAllBytes(Path.Combine(active, "auth.json"), a.Bytes); File.WriteAllBytes(Path.Combine(target, "auth.json"), b.Bytes);
            var stages = new List<SwitchProgress>(); var desktop = new Desktop();
            using (var guard = new GuardedSwitch(target, active, new Validator(), desktop, stages.Add)) {
                await guard.CloseAsync(default); File.WriteAllBytes(Path.Combine(active, "auth.json"), b.Bytes); await guard.OpenAsync(default);
                var after = JsonNode.Parse(File.ReadAllBytes(statePath))!;
                Check(guard.OpenSucceeded && desktop.Closed == 1 && desktop.Opened == 1, "Repair must run inside successful guarded handoff");
                Check(after[ProjectAccountState.Scopes]!["owner"]!.GetValue<string>() == bOwner, "Use official target renderer scope");
                Check(after["local-projects"]!["local-a"] != null && after["local-projects"]!["cloud-b"] != null && after["local-projects"]!["cloud-a"] == null, "Only verified local project crosses account scopes");
                Check(after["remote-projects"]!["remote-b"] != null && after["remote-projects"]!["remote-a"] == null, "Remote target state wins; previous remote state must not leak");
                Check(after[ProjectAccountState.Scopes]!["inactive"]![aOwner]!["globals"]!["remote-projects"]!["remote-a"] != null, "Archive old scope intact");
                Check(after[ProjectAccountState.Atoms]!["private-setting"]!.GetValue<string>() == "B" && after[ProjectAccountState.Atoms]!["thread-sort-key"]!.GetValue<string>() == "recent", "Private settings stay scoped; shared sort preference follows user");
                Check(after["project-appearances"]!["local-a"]!["color"]!.GetValue<string>() == "purple", "Preserve verified project appearance");
                Check(after["sidebar-project-thread-orders"]!["local-a"]!["threadIds"]!.AsArray().Select(n => n!.GetValue<string>()).SequenceEqual(["main"]), "Only verified user threads carry ordering");
                Check(after[ProjectAccountState.Assign]!["main"] != null && after[ProjectAccountState.Assign]!["child"] == null && after[ProjectAccountState.Assign]!["remote"] == null, "Exclude child and nonlocal memberships");
                using (var db = Open(dbPath)) {
                    var rows = db.Query("SELECT * FROM threads").ToDictionary(r => r["id"]!);
                    Check(rows["main"]["model_provider"] == "openai" && rows["main"]["has_user_event"] == "1" && rows["main"]["preview"] == "hello" && rows["main"]["thread_source"] == "user", "Repair provider/preview/user flags together");
                    Check(rows["child"]["model_provider"] == "old-provider" && rows["archived"]["model_provider"] == "old-provider", "No archived/subagent provider mutation");
                    Check(rows["main"]["cwd"] == @"D:\Work", "Normalize official extended Windows path");
                }
                Check(File.ReadAllText(rollout) == contents && File.GetLastWriteTimeUtc(rollout) == DateTimeOffset.FromUnixTimeSeconds(1730000000).UtcDateTime, "Only referenced rollout timestamp changes, never message contents");
                Check(File.ReadAllText(index) == "PRESERVE-INDEX" && File.ReadAllText(statePath + ".bak") == "PRESERVE-OFFICIAL-BACKUP", "Do not rebuild historical index or replace official backup");
                Check(stages.Select(s => s.Percent).SequenceEqual([12, 30, 44, 58, 72, 88, 100]), "Progress reflects actual completed stages");
                using (var repeat = new SessionVisibilityRepair(active, default)) { repeat.Apply(b, null); Check(repeat.RepairedThreads == 0, "Repeated repair is idempotent"); }
                // This explicit rollback tests a failed launch; no real desktop is used.
                guard.RestoreCredential();
                Check(File.ReadAllBytes(statePath).SequenceEqual(original) && File.ReadAllBytes(Path.Combine(active, "auth.json")).SequenceEqual(a.Bytes), "Rollback restores exact original scope/login");
                using var restoredDb = Open(dbPath);
                Check(restoredDb.Query("SELECT model_provider FROM threads WHERE id='main'")[0]["model_provider"] == "old-provider" && File.GetLastWriteTimeUtc(rollout) == originalTime, "Rollback restores database fields and timestamp");
            }
            // Repeated switches A -> B -> A retain the shared verified project and both remote scopes.
            using (var first = new SessionVisibilityRepair(active, default)) first.Apply(b, null);
            using (var second = new SessionVisibilityRepair(active, default)) second.Apply(a, null);
            var roundTrip = JsonNode.Parse(File.ReadAllBytes(statePath))!;
            Check(roundTrip["remote-projects"]!["remote-a"] != null && roundTrip["local-projects"]!["local-a"] != null, "A-B-A restores account's own remote project and shared local group");
            File.WriteAllBytes(statePath, original);
            var lockedClock = Stopwatch.StartNew();
            using (var locker = Open(dbPath)) {
                locker.Query("BEGIN IMMEDIATE");
                using var repair = new SessionVisibilityRepair(active, default);
                Throws(() => repair.Apply(b, null));
                Check(lockedClock.Elapsed < TimeSpan.FromSeconds(3) && File.ReadAllBytes(statePath).SequenceEqual(original), "Busy database fails promptly without touching renderer state"); locker.Rollback();
            }
            File.WriteAllText(statePath, "{broken");
            using (var repair = new SessionVisibilityRepair(active, default)) Throws(() => repair.Apply(b, null));
            Check(File.ReadAllText(statePath) == "{broken", "Corrupt state is not silently replaced");
            File.WriteAllBytes(statePath, original);
            var localRegistry = new[] { new ProjectAccountState.Project("registry-project", new JsonObject(), [@"D:\Work"]) };
            Check(!ProjectAccountState.HasAmbiguousProjectMappings(state, active), "One mapped project does not trigger a duplicate warning");
            var duplicate = (JsonObject)state.DeepClone();
            duplicate["local-projects"]!["registry-project"] = duplicate["local-projects"]!["local-a"]!.DeepClone();
            duplicate[ProjectAccountState.Map]![host]!["registry-project"] = "registry-project";
            duplicate["project-order"]!.AsArray().Add("registry-project");
            duplicate[ProjectAccountState.Assign]!["json-only"] = new JsonObject { ["projectKind"] = "local", ["projectId"] = "registry-project" };
            duplicate["sidebar-project-thread-orders"]!["registry-project"] = new JsonObject { ["threadIds"] = new JsonArray("json-only") };
            Check(ProjectAccountState.HasAmbiguousProjectMappings(duplicate, active), "Canonical and legacy IDs mapped to one project are diagnosed");
            var duplicateOriginal = duplicate.ToJsonString();
            var duplicateSameOwner = ProjectAccountState.Prepare(duplicate, aOwner, active, localRegistry, []);
            Check(JsonNode.DeepEquals(duplicateSameOwner["local-projects"], duplicate["local-projects"]) &&
                JsonNode.DeepEquals(duplicateSameOwner[ProjectAccountState.Assign], duplicate[ProjectAccountState.Assign]) &&
                JsonNode.DeepEquals(duplicateSameOwner["sidebar-project-thread-orders"], duplicate["sidebar-project-thread-orders"]),
                "Ambiguous aliases retain both entries, all memberships and JSON-only thread order");
            var duplicateOtherOwner = ProjectAccountState.Prepare(duplicate, bOwner, active, localRegistry, []);
            Check(duplicateOtherOwner["local-projects"]?["local-a"] == null && duplicateOtherOwner["local-projects"]?["registry-project"] == null &&
                JsonNode.DeepEquals(duplicateOtherOwner[ProjectAccountState.Scopes]!["inactive"]![aOwner]!["globals"]![ProjectAccountState.Assign], duplicate[ProjectAccountState.Assign]),
                "Ambiguous projects are skipped for another scope while original associations remain archived intact");
            Check(duplicate.ToJsonString() == duplicateOriginal, "Planning never mutates its input");
            duplicate.Remove(ProjectAccountState.Scopes);
            duplicate["electron-owner-value:selected-project:fixture"] = new JsonObject { ["type"] = "local", ["projectId"] = "registry-project" };
            var duplicateBytes = JsonSerializer.SerializeToUtf8Bytes(duplicate); File.WriteAllBytes(statePath, duplicateBytes);
            using (var repair = new SessionVisibilityRepair(active, default)) {
                var duplicateStages = new List<SwitchProgress>(); repair.Apply(b, duplicateStages.Add);
                Check(repair.ProjectNotice != null && duplicateStages.Any(stage => stage.Notice == repair.ProjectNotice), "Unscoped native duplicate state reports the unresolved result");
                Check(File.ReadAllBytes(statePath).SequenceEqual(duplicateBytes), "Native state, both project entries and owner-value keys stay byte-for-byte intact");
                using var db = Open(dbPath);
                Check(db.Query("SELECT id,project_id FROM threads").Count == 4 && db.Query("SELECT id FROM threads WHERE project_id='registry-project'").Count == 4 && File.ReadAllText(rollout) == contents,
                    "Duplicate diagnostics neither delete sessions nor alter database project memberships or rollout contents");
            }
            File.WriteAllBytes(statePath, original);
            var deleted = (JsonObject)state.DeepClone();
            deleted["app-server-pending-project-deletions-by-host"] = new JsonObject { [host] = new JsonObject { ["local-a"] = new JsonObject { ["projectId"] = "registry-project" } } };
            Check(ProjectAccountState.Prepare(deleted, bOwner, active, localRegistry, [])["local-projects"]?["local-a"] == null,
                "Pending project deletion must not be resurrected during switch");
            var ambiguous = (JsonObject)state.DeepClone(); ambiguous.Remove(ProjectAccountState.Map);
            ambiguous["local-projects"]!["another-local"] = ambiguous["local-projects"]!["local-a"]!.DeepClone();
            Check(ProjectAccountState.Prepare(ambiguous, bOwner, active, localRegistry, [])["local-projects"]?["local-a"] == null,
                "Ambiguous roots without stable IDs cannot invent project membership");
            var conflicting = (JsonObject)state.DeepClone();
            conflicting[ProjectAccountState.Scopes]!["inactive"]![bOwner]!["globals"]!["local-projects"]!["local-a"] = new JsonObject { ["rootPaths"] = new JsonArray(@"D:\Other"), ["chatGptBacking"] = new JsonObject() };
            var preserved = ProjectAccountState.Prepare(conflicting, bOwner, active, localRegistry, []);
            Check(preserved["local-projects"]!["local-a"]!["chatGptBacking"] is JsonObject && preserved[ProjectAccountState.Assign]?["main"] == null,
                "An existing target cloud project cannot be overwritten by a colliding local ID");
            Check(ProjectAccountState.PathKey(@"\\?\D:\Work\Folder\..") == ProjectAccountState.PathKey("d:/work") && ProjectAccountState.PathKey(@"\\?\UNC\server\share\work") == ProjectAccountState.PathKey(@"\\server\share\work"),
                "Windows path aliases are normalized lexically without accessing network/workspace paths");
            Check(JsonNode.DeepEquals(ProjectAccountState.Prepare(new JsonObject { ["old-state"] = 7 }, bOwner, active, [], []), new JsonObject { ["old-state"] = 7 }),
                "Legacy unscoped state remains intact without inventing an owner");
            var unknownOwner = Credential(null, "workspace-b");
            using (var repair = new SessionVisibilityRepair(active, default)) Throws(() => repair.Apply(unknownOwner, null));
            Check(File.ReadAllBytes(statePath).SequenceEqual(original), "Missing owner claims cannot clear existing project groups");
            using (var repair = new SessionVisibilityRepair(active, new CancellationToken(true))) Throws(() => repair.Apply(b, null));
            Check(File.ReadAllBytes(statePath).SequenceEqual(original), "Cancellation never writes partial project state");
            using (var repair = new SessionVisibilityRepair(active, default)) {
                repair.Apply(b, null);
                File.WriteAllText(statePath, "{\"written-by-another-process\":true}");
                Throws(repair.Restore);
                Check(File.ReadAllText(statePath).Contains("written-by-another-process"), "Rollback refuses to overwrite another process's renderer-state write");
            }
            File.WriteAllBytes(statePath, original);
            var secondDb = Path.Combine(active, "sqlite"); Directory.CreateDirectory(secondDb); File.WriteAllText(Path.Combine(secondDb, "state_5.sqlite"), "invalid-database");
            using (var repair = new SessionVisibilityRepair(active, default)) Throws(() => repair.Apply(b, null));
            Check(File.ReadAllBytes(statePath).SequenceEqual(original) && File.ReadAllText(Path.Combine(secondDb, "state_5.sqlite")) == "invalid-database", "Invalid secondary database cannot partially rewrite state or be recreated");
            var empty = Path.Combine(root, "new-computer"); Directory.CreateDirectory(empty);
            using (var repair = new SessionVisibilityRepair(empty, default)) repair.Apply(b, null);
            Check(!Directory.EnumerateFileSystemEntries(empty).Any(), "New computer without histories creates no phantom state/database");
            var largeDb = Path.Combine(empty, "state_5.sqlite"); File.WriteAllBytes(largeDb, []);
            using (var db = Open(largeDb)) {
                db.Query("CREATE TABLE threads(id TEXT PRIMARY KEY,model_provider TEXT,preview TEXT,source TEXT,thread_source TEXT,has_user_event INTEGER,first_user_message TEXT,archived INTEGER,rollout_path TEXT,cwd TEXT)");
                db.Query("WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<25000) INSERT INTO threads SELECT CAST(x AS TEXT),'openai','hello','cli','user',1,'hello',0,'missing.jsonl','D:\\Work' FROM n");
            }
            using (var repair = new SessionVisibilityRepair(empty, default)) { repair.Apply(b, null); Check(repair.RepairedThreads == 0, "Large already-correct histories do not hit the changed-row cap or get rewritten"); }
            using (var db = Open(largeDb)) db.Query("UPDATE threads SET model_provider='old-provider'");
            using (var repair = new SessionVisibilityRepair(empty, default)) { repair.Apply(b, null); Check(repair.RepairedThreads == 0, "25,000 missing rollouts are skipped without hiding other histories or aborting on a row cap"); }
            var compressed = Path.Combine(empty, "compressed.jsonl.zst");
            var compressedContent = Encoding.UTF8.GetBytes("{\"type\":\"session_meta\",\"payload\":{\"id\":\"compressed\",\"source\":\"cli\"}}\n{\"message\":\"PRESERVE\"}\n");
            using (var compressor = new ZstdSharp.Compressor()) File.WriteAllBytes(compressed, compressor.Wrap(compressedContent).ToArray());
            var compressedBefore = File.ReadAllBytes(compressed);
            var history = Path.Combine(empty, "history_9.sqlite"); File.WriteAllBytes(history, []);
            using (var db = Open(history)) {
                db.Query("CREATE TABLE _sqlx_migrations(version INTEGER,success INTEGER)"); db.Query("INSERT INTO _sqlx_migrations VALUES(9,1)");
                db.Query("CREATE TABLE thread_realtime_items(thread_id TEXT,item_json TEXT,rollout_ordinal INTEGER,item_id TEXT)");
                db.Query("CREATE INDEX idx_thread_realtime_observed ON thread_realtime_items(thread_id,json_extract(item_json,'$.observed_at_ms'),rollout_ordinal,item_id) WHERE json_extract(item_json,'$.observed_at_ms') IS NOT NULL");
                db.Query("INSERT INTO thread_realtime_items VALUES('compressed','{\"observed_at_ms\":1}',1,'original-message')");
            }
            var historyBefore = File.ReadAllBytes(history);
            using (var db = Open(largeDb)) {
                db.Query("ALTER TABLE threads ADD COLUMN updated_at INTEGER");
                db.Query("INSERT INTO threads VALUES('compressed','old-provider','hello','cli','user',1,'hello',0,'compressed.jsonl','D:\\Work',1730000000)");
                db.Query("INSERT INTO threads VALUES('direct','old-provider','hello','cli','user',1,'hello',0,'compressed.jsonl.zst','D:\\Work',1730000000)");
            }
            using (var repair = new SessionVisibilityRepair(empty, default)) {
                repair.Apply(b, null); Check(repair.RepairedThreads == 2, "Both compressed sibling and explicit compressed path remain eligible alongside missing histories");
                Check(File.ReadAllBytes(compressed).SequenceEqual(compressedBefore) && File.ReadAllBytes(history).SequenceEqual(historyBefore), "Compressed conversation bytes and newer expression/partial history indexes remain byte-for-byte unchanged");
                Check(File.GetLastWriteTimeUtc(compressed) == DateTimeOffset.FromUnixTimeSeconds(1730000000).UtcDateTime, "Compressed session identity is read before timestamp reconciliation");
                repair.Restore();
            }
            var external = Path.Combine(root, "external"); Directory.CreateDirectory(external); File.WriteAllText(Path.Combine(external, "state_5.sqlite"), "KEEP");
            var linked = Path.Combine(root, "linked"); Directory.CreateDirectory(linked);
            StoragePathChecks.CreateJunction(Path.Combine(linked, "sqlite"), external);
            using (var repair = new SessionVisibilityRepair(linked, default)) Throws(() => repair.Apply(b, null));
            Check(File.ReadAllText(Path.Combine(external, "state_5.sqlite")) == "KEEP", "Inner junction cannot mutate external files");
            Directory.Delete(Path.Combine(linked, "sqlite"));
            CheckSidebar(root, aOwner, bOwner, b);
            Console.WriteLine($"PASS: {passed} isolated project/session and guarded-switch assertions."); return 0;
        } finally { Directory.Delete(root, true); }
    }
    private static void CheckSidebar(string root, string first, string next, LoginCredential target)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "sidebar")).FullName;
        var path = Path.Combine(dir, ".codex-global-state.sqlite");
        var old = Path.Combine(dir, ".codex-global-state.json"); File.WriteAllText(old, "obsolete");
        File.WriteAllBytes(path, []);
        var source = "electron-owner-atoms:" + first; var dest = "electron-owner-atoms:" + next;
        const string order = "unified-sidebar-project-order-v1", expanded = "sidebar-project-expanded-v1-codex:a",
            list = "sidebar-project-list-expanded-v1", pins = "app-server-pinned-thread-order-v1";
        using var db = Open(path);
        db.Query("PRAGMA user_version=1");
        db.Query("CREATE TABLE settings(scope TEXT,key TEXT,value TEXT, PRIMARY KEY(scope,key))");
        void Put(string scope, string key, object value) => db.Query("INSERT INTO settings VALUES(?,?,?)",scope,key,JsonSerializer.Serialize(value));
        string? Read(string key) => db.Query("SELECT value FROM settings WHERE scope=? AND key=?",dest,key).SingleOrDefault()?["value"];
        Put("global","electron-renderer-content-owner",first);
        Put("global","local-projects",new { a = new {}, b = new {} });
        Put("global",ProjectAccountState.Hosts,new { t1="local",t2="remote" });
        Put(source, order, new[] {"codex:project:b","private-source","codex:project:a"});
        Put(dest, order, new[] {"codex:project:a","remote","codex:project:b"});
        const string sections = "sidebar-custom-sections-v3";
        Put(source,sections,new { original = new { sections = new[] {
            new { hostSectionIds = new { local="same" }, itemKeys = new[]{"codex:project:b","codex:project:a","codex:project:a","codex:thread:local:t1","codex:project:private"} }
        } } });
        Put(dest,sections,new { other = new { sections = new[] {
            new { hostSectionIds = new { local="same" }, itemKeys = new[]{"private"} },
            new { hostSectionIds = new { local="different" }, itemKeys = new[]{"codex:project:b"} }
        } } });
        var originalSections = Read(sections);
        Put(source, expanded, false); Put(dest, list, true);
        var state = Path.Combine(dir,"state_5.sqlite"); File.WriteAllBytes(state, []);
        using var local = Open(state);
        local.Query("CREATE TABLE threads(id TEXT,archived INTEGER,thread_section_id INTEGER,section_position INTEGER)");
        local.Query("CREATE TABLE thread_sections(id INTEGER,name TEXT)");
        local.Query("INSERT INTO thread_sections VALUES(1,'Pinned')");
        local.Query("INSERT INTO threads VALUES ('t1',0,1,1),('t2',0,1,0)");
        using var repair = new SessionVisibilityRepair(dir,default);
        repair.Apply(target,null);
        var groups = JsonNode.Parse(Read(sections)!)!["other"]!["sections"]!;
        Check(groups[0]!["itemKeys"]!.ToJsonString() == """["private","codex:project:a"]""" &&
            groups[1]!["itemKeys"]!.ToJsonString() == """["codex:project:b"]""", "Only append missing local projects once without moving existing projects or chats");
        Check(Read(order) == """["codex:project:b","remote","codex:project:a"]""" && Read(expanded) == "false" && Read(list) == null,
            "Native sidebar preserves private slots, local order, default and explicit collapse");
        Check(Read(pins) == """["t1"]""" && File.ReadAllText(old) == "obsolete","Only verified local pins seed new owner, JSON stays untouched");
        repair.Restore();
        Check(Read(sections) == originalSections,"Restore exact sections on rollback");
        Check(Read(expanded) == null && Read(list) == "true" && Read(pins) == null && Read(order)!.StartsWith("""["codex:project:a"""), "Native sidebar rollback");
        var sourceSections = JsonNode.Parse(db.Query("SELECT value FROM settings WHERE scope=? AND key=?",source,sections).Single()["value"]!);
        var restricted = JsonNode.Parse(originalSections!);
        var locals = JsonNode.Parse("""{"local-projects":{"a":{},"b":{}}}""")!.AsObject();
        Check(!DesktopSidebar.FillSections(sourceSections,restricted,locals,locals,["codex:project:a"]),"Pinned projects stay out of custom groups");
        locals["local-projects"]!["a"]!["chatGptBacking"] = true;
        Check(!DesktopSidebar.FillSections(sourceSections,restricted,locals,locals,[]),"Cloud project cannot be added to local groups");
        locals["local-projects"]!["a"]!.AsObject().Clear();
        locals["app-server-pending-project-deletions-by-host"] = JsonNode.Parse("""{"local":{"a":{}}}""");
        Check(!DesktopSidebar.FillSections(sourceSections,restricted,locals,locals,[]),"Pending deletion is respected");
        Put(dest,pins,Array.Empty<string>());
        using var repeat = new SessionVisibilityRepair(dir,default);
        repeat.Apply(target,null);
        Check(Read(pins) == "[]" && Read("unified-sidebar-pinned-order-v1") == null,"Explicit unpin is retained");
    }
    private static ProfileSqlite Open(string path) => new(path, true, default, Stopwatch.StartNew(), TimeSpan.FromSeconds(10));
    private static void Throws(Action action) { try { action(); } catch (Exception ex) when (ex is IOException or OperationCanceledException) { passed++; return; } throw new Exception("Expected protected failure"); }
    internal static LoginCredential Credential(string? user, string account)
    {
        string Jwt(object claims) => "e30." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";
        var auth = new Dictionary<string, object?> { ["user_id"] = user, ["chatgpt_account_id"] = account };
        var access = Jwt(new Dictionary<string, object?> { ["https://api.openai.com/auth"] = auth });
        var id = Jwt(new Dictionary<string, object?> { ["email"] = "fixture@example.test", ["https://api.openai.com/auth"] = auth });
        return LoginCredential.Parse(JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { access_token = access, id_token = id, account_id = account, refresh_token = "synthetic" } }));
    }
    private sealed class Validator : ILoginValidator { public Task ValidateAsync(LoginCredential credential, CancellationToken ct) => Task.CompletedTask; }
    private sealed class Desktop : IDesktopOperations {
        internal int Closed, Opened;
        public Task CloseAsync(CancellationToken ct) { Closed++; return Task.CompletedTask; }
        public Task OpenAsync(CancellationToken ct) { Opened++; return Task.CompletedTask; }
    }
}
