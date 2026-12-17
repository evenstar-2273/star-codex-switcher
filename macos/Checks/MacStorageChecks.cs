using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexAccountSwitcher.Core;

internal static class MacStorageChecks
{
    public static int Run()
    {
        if (!OperatingSystem.IsMacOS()) return 1;
        var root = SecureFiles.ResolveStorageRoot(Path.Combine(Path.GetTempPath(), "star-mac-check-中文 空格-" + Guid.NewGuid().ToString("N")));
        var count = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); count++; Console.WriteLine("Mac storage: " + label); }
        void Rejected(Action action) { try { action(); } catch (IOException) { count++; return; } throw new Exception("Unsafe path was accepted at check " + (count + 1)); }
        SecureFiles.CreatePrivateDirectory(root);
        try {
            var store = Path.Combine(root, "store"); SecureFiles.CreatePrivateDirectory(store);
            var credential = Path.Combine(store, "auth.json"); SecureFiles.AtomicWrite(credential, "fixture-only"u8.ToArray());
            Check(File.GetUnixFileMode(store) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "Directory must be 0700");
            Check(File.GetUnixFileMode(credential) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Credentials must be 0600");
            SecureFiles.AtomicWrite(credential, "replacement"u8.ToArray());
            Check(File.ReadAllText(credential) == "replacement", "Existing credentials update atomically");
            var alias = Path.Combine(root, "alias"); Directory.CreateSymbolicLink(alias, store);
            Check(SecureFiles.ResolveStorageRoot(alias) == store, "Configured root aliases resolve once");
            File.Delete(alias); Directory.CreateSymbolicLink(alias, Path.Combine(root, "missing"));
            Rejected(() => SecureFiles.ResolveStorageRoot(alias)); File.Delete(alias);
            var linked = Path.Combine(store, "external"); Directory.CreateSymbolicLink(linked, root);
            Rejected(() => SecureFiles.AtomicWrite(Path.Combine(linked, "auth.json"), []));
            Rejected(() => SecureFiles.DeleteOwnedDirectory(root, store));
            Check(File.ReadAllText(credential) == "replacement", "Rejected deletion preserves stored data");
            File.Delete(linked);
            Rejected(() => SecureFiles.DeleteOwnedDirectory(store, root));
            Rejected(() => SecureFiles.DeleteOwnedDirectory(root, root));
            var emptyHome = Path.Combine(root, "fresh"); SecureFiles.CreatePrivateDirectory(emptyHome);
            var target = Identity();
            var local = "/Users/fixture/Work";
            var scopes = new JsonObject {
                [ProjectAccountState.Scopes] = new JsonObject { ["owner"] = "old", ["inactive"] = new JsonObject() },
                ["local-projects"] = new JsonObject { ["local"] = new JsonObject { ["rootPaths"] = new JsonArray(local), ["name"] = "Work", ["private"] = "old" } },
                [ProjectAccountState.Map] = new JsonObject { ["local:" + emptyHome] = new JsonObject { ["local"] = "server" } },
                [ProjectAccountState.Assign] = new JsonObject { ["chat"] = new JsonObject { ["projectKind"] = "local", ["projectId"] = "local" } }
            };
            var prepared = ProjectAccountState.Prepare(scopes, "new", emptyHome,
                [new("server", new JsonObject { ["codex.chatGptBacking"] = new JsonObject() }, [local])],
                [new("chat", "server", local, true, null), new("unknown", "server", local, true, null)]);
            Check(prepared[ProjectAccountState.Assign]?["chat"]?["projectId"]?.GetValue<string>() == "local" &&
                prepared[ProjectAccountState.Assign]?["unknown"] == null && prepared["local-projects"]?["local"]?["private"] == null,
                "Only verified local projects and explicitly assigned threads survive backing metadata changes");
            using (var repair = new SessionVisibilityRepair(emptyHome, default)) { repair.Apply(target, null); Check(repair.RepairedThreads == 0, "A new computer needs no existing database"); }
            Check(!Directory.EnumerateFileSystemEntries(emptyHome).Any(), "No phantom state is generated on fresh install");
            var dbPath = Path.Combine(emptyHome, "state_5.sqlite"); File.WriteAllBytes(dbPath, []);
            var compressed = Path.Combine(emptyHome, "chat.jsonl.zst");
            var history = Encoding.UTF8.GetBytes("{\"type\":\"session_meta\",\"payload\":{\"id\":\"chat\",\"source\":\"cli\"}}\n{\"message\":\"KEEP-ALL-CONVERSATIONS\"}\n");
            using (var compressor = new ZstdSharp.Compressor()) File.WriteAllBytes(compressed, compressor.Wrap(history).ToArray());
            var originalBytes = File.ReadAllBytes(compressed);
            using (var db = Open(dbPath)) {
                db.Query("CREATE TABLE threads(id TEXT PRIMARY KEY,model_provider TEXT,preview TEXT,source TEXT,thread_source TEXT,has_user_event INTEGER,first_user_message TEXT,archived INTEGER,rollout_path TEXT,cwd TEXT,updated_at INTEGER)");
                db.Query("INSERT INTO threads VALUES('chat','previous','hello','cli','user',1,'hello',0,'chat.jsonl','/Users/fixture/Work',1730000000)");
                db.Query("INSERT INTO threads VALUES('missing','previous','hello','cli','user',1,'hello',0,'missing.jsonl','/Users/fixture/work',1730000000)");
            }
            using (var repair = new SessionVisibilityRepair(emptyHome, default)) {
                repair.Apply(target, null);
                Check(repair.RepairedThreads == 1, "Missing histories do not block healthy compressed conversations");
                Check(File.ReadAllBytes(compressed).SequenceEqual(originalBytes), "Compressed conversations remain byte-for-byte unchanged");
                using (var db = Open(dbPath)) Check(db.Query("SELECT model_provider FROM threads WHERE id='chat'")[0]["model_provider"] == "openai", "macOS SQLite restores visibility");
                repair.Restore();
            }
            using (var db = Open(dbPath)) Check(db.Query("SELECT model_provider FROM threads WHERE id='chat'")[0]["model_provider"] == "previous", "Failed launch can restore original index");
            Check(ProjectAccountState.PathKey("/Users/fixture/Work") != ProjectAccountState.PathKey("/Users/fixture/work"), "Case-sensitive paths must not be merged");
            Console.WriteLine($"PASS: {count} macOS private-storage, fresh-install, SQLite and conversation preservation checks.");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine($"Mac storage failed after {count} assertions: {ex}"); throw;
        } finally {
            // Remove only these test-created links, never their destinations.
            foreach (var link in new[] { Path.Combine(root, "alias"), Path.Combine(root, "store", "external") })
                if (new FileInfo(link).LinkTarget != null) File.Delete(link);
            SecureFiles.DeleteOwnedDirectory(Path.GetDirectoryName(root)!, root);
        }
    }
    private static ProfileSqlite Open(string path) => new(path, true, default, Stopwatch.StartNew(), TimeSpan.FromSeconds(10));
    private static LoginCredential Identity()
    {
        var claims = new Dictionary<string, object> { ["https://api.openai.com/auth"] = new { user_id = "fixture-user", chatgpt_account_id = "fixture-workspace" }, ["email"] = "fixture@example.test" };
        var jwt = "e30." + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".fixture";
        return LoginCredential.Parse(JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { access_token = jwt, id_token = jwt, account_id = "fixture-workspace" } }));
    }
}
