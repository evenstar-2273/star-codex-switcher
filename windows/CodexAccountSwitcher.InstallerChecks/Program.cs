using System.Diagnostics;
using System.IO;
using CodexAccountSwitcher;
using Microsoft.Win32;

if (args.Length == 3 && args[0] == "--rollback-faults") return await RollbackFaultChecks.RunAsync(args[1], args[2]);

if (args.Length != 5) { Console.Error.WriteLine("Usage: InstallerChecks <test setup> <installed app> <test root> <test uninstall registry key> <previous executable>"); return 2; }
var setup = Path.GetFullPath(args[0]);
var target = Path.GetFullPath(args[1]);
var root = Path.GetFullPath(args[2]);
var registryKey = args[3];
var previous = Path.GetFullPath(args[4]);
if (!registryKey.StartsWith(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\StarCodexInstallerTest-", StringComparison.Ordinal)) throw new Exception("Test-only registry key required.");
if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new Exception("Test app must be inside the test root.");
Environment.SetEnvironmentVariable("CODEX_SWITCHER_DATA_HOME", Path.Combine(root, "账号数据"));
Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(root, "codex"));
Environment.SetEnvironmentVariable("CODEX_CLI_PATH", Path.Combine(root, "no-cli.exe"));
var sentinel = Path.Combine(root, "账号数据", "preserve.txt");
var marker = File.ReadAllText(sentinel);
var appHash = UpdateInstaller.Hash(target);
var oldHash = UpdateInstaller.Hash(previous);
var setupHash = UpdateInstaller.Hash(setup);
var version = FileVersionInfo.GetVersionInfo(target).FileVersion!;
var oldVersion = FileVersionInfo.GetVersionInfo(previous).FileVersion!;
Check(Version.Parse(oldVersion) < Version.Parse(version), "The previous executable must be an older version.");
var job = new UpdateJob(target, setup, setupHash, oldHash, version, 0, 0, "installer", appHash);
var preservationFile = Path.Combine(root, "preservation-hashes.json");
var preserved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(preservationFile))!;
CheckPreserved("before updates");
RestoreOld();
await UpdateInstaller.ApplyInstalledAsync(job, path => UpdateInstaller.LaunchAndVerifyAsync(path, selfTest: true), registryKey);
Check(UpdateInstaller.Hash(target) == appHash, "Installed upgrade has the new executable.");
Check(RegisteredVersion() == version, "Installed upgrade records the new version.");
Check(File.ReadAllText(sentinel) == marker, "Install update preserves account marker.");
CheckPreserved("successful update");
RestoreOld();
await ExpectStartupRollback(job, "startup-rollback");
Check(UpdateInstaller.Hash(target) == oldHash, "Failed start rolls back installed executable.");
Check(RegisteredVersion() == oldVersion, "Rollback restores old registration version.");
CheckPreserved("startup rollback");
var failed = false; var launched = false;
try { await UpdateInstaller.ApplyInstalledAsync(job with { Sha256 = new string('0',64) }, _ => { launched = true; return Task.CompletedTask; }, registryKey); }
catch (IOException) { failed = true; }
Check(failed && !launched && UpdateInstaller.Hash(target) == oldHash, "Invalid setup hash cannot install or relaunch.");
failed = false;
try { await UpdateInstaller.ApplyInstalledAsync(job with { OldSha256 = new string('0',64) }, _ => Task.CompletedTask, registryKey); }
catch (IOException) { failed = true; }
Check(failed && UpdateInstaller.Hash(target) == oldHash, "Concurrent initial modification is not overwritten.");
failed = false;
try {
    await UpdateInstaller.ApplyInstalledAsync(job, path => {
        File.WriteAllText(path, "concurrent replacement");
        throw new IOException("simulated concurrent replacement");
    }, registryKey);
} catch (IOException) { failed = true; }
Check(failed && File.ReadAllText(target) == "concurrent replacement", "Concurrent post-install replacement is not overwritten by rollback.");
RestoreOld();
await UpdateInstaller.ApplyInstalledAsync(job, path => UpdateInstaller.LaunchAndVerifyAsync(path, selfTest: true), registryKey);
Check(UpdateInstaller.Hash(target) == appHash, "Final upgraded executable restored for uninstall checks.");
Check(File.ReadAllText(sentinel) == marker, "All paths preserve account data.");
// A new helper can also update a legacy-named installation transactionally.
var legacy = Path.Combine(Path.GetDirectoryName(target)!, Distribution.LegacyExecutableName);
File.Delete(target); File.Copy(previous, legacy);
using (var key = Registry.CurrentUser.OpenSubKey(registryKey, writable: true)!) {
    key.SetValue("DisplayVersion", oldVersion);
    key.SetValue("DisplayName", Distribution.LegacyDisplayName);
    key.SetValue("DisplayIcon", legacy);
}
var uninstaller = Path.Combine(Path.GetDirectoryName(target)!, "Uninstall.exe");
var uninstallHash = UpdateInstaller.Hash(uninstaller);
var renamedJob = job with { Target = legacy };
await ExpectStartupRollback(renamedJob, "legacy-startup-rollback");
Check(!File.Exists(target) && UpdateInstaller.Hash(legacy) == oldHash, "Legacy migration startup failure restores only the original filename.");
Check(UpdateInstaller.Hash(uninstaller) == uninstallHash, "Legacy migration rollback restores uninstaller.");
using (var key = Registry.CurrentUser.OpenSubKey(registryKey)!) {
    Check((string?)key.GetValue("DisplayName") == Distribution.LegacyDisplayName && (string?)key.GetValue("DisplayIcon") == legacy &&
        (string?)key.GetValue("DisplayVersion") == oldVersion, "Legacy migration rollback preserves all visible registration fields.");
}
Check(!File.Exists(Path.Combine(Path.GetDirectoryName(target)!, ".star-migration.ini")), "Rollback removes its migration marker.");
CheckPreserved("legacy rollback");
await UpdateInstaller.ApplyInstalledAsync(renamedJob, path => UpdateInstaller.LaunchAndVerifyAsync(path, selfTest: true), registryKey);
for (var attempt = 0; attempt < 100 && File.Exists(legacy); attempt++) await Task.Delay(100);
Check(UpdateInstaller.Hash(target) == appHash && !File.Exists(legacy), "Ready migration runs the new filename and removes the temporary alias.");
using (var key = Registry.CurrentUser.OpenSubKey(registryKey)!) {
    Check((string?)key.GetValue("DisplayName") == Distribution.DisplayName && (string?)key.GetValue("DisplayIcon") == target, "Ready migration registers the new product and executable.");
}
Check(File.ReadAllText(sentinel) == marker, "Renamed migration preserves account data.");
CheckPreserved("all updater paths");
Console.WriteLine($"PASS: installed updater {oldVersion} -> {version}; NSIS invocation, application checksum, restart readiness, startup rollback, invalid hash, concurrent initial and post-install modifications, preserved account data.");
return 0;
string? RegisteredVersion() { using var key = Registry.CurrentUser.OpenSubKey(registryKey); return key?.GetValue("DisplayVersion") as string; }
void RestoreOld() {
    File.Copy(previous, target, true);
    using var key = Registry.CurrentUser.OpenSubKey(registryKey, writable: true) ?? throw new Exception("Isolated test registration is missing.");
    key.SetValue("DisplayVersion", oldVersion);
}
async Task ExpectStartupRollback(UpdateJob update, string stage) {
    var expected = new IOException("simulated " + stage);
    try { await UpdateInstaller.ApplyInstalledAsync(update, _ => throw expected, registryKey); }
    catch (Exception error) {
        File.WriteAllText(Path.Combine(root, stage + ".txt"), $"Expected failure: {ReferenceEquals(error, expected)}\nRegistered version: {RegisteredVersion()}\nHResult: {error.HResult:X8}\n{error}");
        if (!ReferenceEquals(error, expected)) throw; // Never mistake a rollback error for the injected startup failure.
        return;
    }
    throw new Exception("Expected injected startup failure: " + stage);
}
void CheckPreserved(string stage) {
    foreach (var (relative, hash) in preserved) {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        Check(path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Synthetic preservation path must stay in test directory.");
        Check(File.Exists(path) && string.Equals(UpdateInstaller.Hash(path), hash, StringComparison.OrdinalIgnoreCase), $"{stage}: preserved data changed: {relative}");
    }
}
static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
