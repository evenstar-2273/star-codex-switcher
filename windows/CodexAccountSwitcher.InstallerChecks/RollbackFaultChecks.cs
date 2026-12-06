using System.Diagnostics;
using System.IO;
using System.Text.Json;
using CodexAccountSwitcher;
using Microsoft.Win32;

internal static class RollbackFaultChecks
{
    private const string OldVersion = "1.0.20.0";
    internal static async Task<int> RunAsync(string fixture, string output)
    {
        fixture = Path.GetFullPath(fixture); output = Path.GetFullPath(output);
        if (Directory.Exists(output)) throw new IOException("Fault test output must be a new isolated directory.");
        Directory.CreateDirectory(output);
        string[] cases = ["success", "startup-failure", "installer-failure", "invalid-payload", "changed-before-install",
            "uninstaller-transient-lock", "uninstaller-permanent-lock", "program-transient-lock", "program-permanent-lock",
            "concurrent-program", "concurrent-registration", "legacy-startup-failure", "legacy-uninstaller-lock", "existing-alias"];
        var failed = 0;
        foreach (var name in cases) {
            try { await RunCaseAsync(fixture, output, name); Console.WriteLine("PASS: " + name); }
            catch (Exception error) {
                failed++; Console.WriteLine($"FAIL: {name}\n{error}");
                File.WriteAllText(Path.Combine(output, name + "-failure.txt"), error.ToString());
            }
        }
        var result = $"{(failed == 0 ? "PASS" : "FAIL")}: {cases.Length - failed}/{cases.Length} isolated installed-update cases; account, credential, settings and session hashes checked in every case.";
        File.WriteAllText(Path.Combine(output, "result.txt"), result); Console.WriteLine(result);
        return failed == 0 ? 0 : 1;
    }

    private static async Task RunCaseAsync(string fixture, string output, string name)
    {
        var root = Path.Combine(output, name);
        var install = Path.Combine(root, "安装 程序"); var payload = Path.Combine(root, "payload");
        Directory.CreateDirectory(install); Directory.CreateDirectory(payload);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(fixture)!)) File.Copy(file, Path.Combine(payload, Path.GetFileName(file)));
        var setup = Path.Combine(payload, Path.GetFileName(fixture));
        var legacy = name.StartsWith("legacy-", StringComparison.Ordinal);
        var target = Path.Combine(install, legacy ? Distribution.LegacyExecutableName : Distribution.ExecutableName);
        var other = Path.Combine(install, legacy ? Distribution.ExecutableName : Distribution.LegacyExecutableName);
        var uninstaller = Path.Combine(install, "Uninstall.exe");
        File.WriteAllText(target, "old synthetic executable"); File.WriteAllText(uninstaller, "old synthetic uninstaller");
        if (name == "existing-alias") File.WriteAllText(other, "existing independent alias");
        var oldHash = UpdateInstaller.Hash(target); var oldUninstallerHash = UpdateInstaller.Hash(uninstaller);
        var otherHash = File.Exists(other) ? UpdateInstaller.Hash(other) : null;
        var data = Path.Combine(root, "账号数据"); var codex = Path.Combine(root, "codex");
        foreach (var (path, contents) in new Dictionary<string, string> {
            [Path.Combine(data, "accounts.json")] = "{\"accounts\":[{\"id\":\"synthetic-only\"}]}",
            [Path.Combine(data, "profiles", "synthetic-only", "auth.json")] = "{\"tokens\":{\"access_token\":\"test-only\"}}",
            [Path.Combine(data, "settings.json")] = "{\"refreshIntervalMinutes\":5}",
            [Path.Combine(codex, "auth.json")] = "{\"tokens\":{\"refresh_token\":\"synthetic-only\"}}",
            [Path.Combine(codex, "config.toml")] = "model = \"synthetic-only\"",
            [Path.Combine(codex, "sessions", "2026", "test.jsonl")] = "{\"type\":\"synthetic-session\"}\n",
            [Path.Combine(codex, "state_5.sqlite")] = "synthetic database preservation marker"
        }) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, contents); }
        var dataBefore = DataHashes();
        var keyName = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\StarCodexInstallerTest-" + Guid.NewGuid().ToString("N");
        using var registration = Registry.CurrentUser.CreateSubKey(keyName);
        registration.SetValue("DisplayVersion", OldVersion); registration.SetValue("DisplayName", "Old synthetic installation");
        registration.SetValue("DisplayIcon", target);
        var configPath = Path.Combine(root, "fixture.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new { root, registryKey = keyName, exitCode = name == "installer-failure" ? 23 : 0 }));
        var environment = new Dictionary<string, string?>();
        foreach (var (key, value) in new Dictionary<string, string> {
            ["STAR_INSTALLER_FIXTURE_CONFIG"] = configPath, ["CODEX_SWITCHER_DATA_HOME"] = data,
            ["CODEX_HOME"] = codex, ["CODEX_CLI_PATH"] = Path.Combine(root, "no-cli.exe")
        }) { environment[key] = Environment.GetEnvironmentVariable(key); Environment.SetEnvironmentVariable(key, value); }
        FileStream? fileLock = null; Task releaseLock = Task.CompletedTask;
        var expected = new IOException("Injected startup failure: " + name);
        try {
            var hash = UpdateInstaller.Hash(setup); var version = FileVersionInfo.GetVersionInfo(setup).FileVersion!;
            var job = new UpdateJob(target, setup, hash, oldHash, version, 0, 0, "installer", hash);
            if (name == "invalid-payload") job = job with { Sha256 = new string('0', 64) };
            if (name == "changed-before-install") File.WriteAllText(target, "external before installation");
            Exception? failure = null; var launched = false;
            try {
                await UpdateInstaller.ApplyInstalledAsync(job, path => {
                    launched = true;
                    if (name == "success") return Task.CompletedTask;
                    if (name.Contains("lock", StringComparison.Ordinal)) {
                        var lockedPath = name.StartsWith("program-", StringComparison.Ordinal) ? path : uninstaller;
                        fileLock = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (name.Contains("transient", StringComparison.Ordinal)) {
                            var captured = fileLock;
                            releaseLock = Task.Run(async () => { await Task.Delay(600); captured.Dispose(); });
                        }
                    }
                    if (name == "concurrent-program") File.WriteAllText(path, "external after installation");
                    if (name == "concurrent-registration") registration.SetValue("DisplayVersion", "99.0.0.0");
                    throw expected;
                }, keyName);
            } catch (Exception error) { failure = error; }
            var registeredVersion = registration.GetValue("DisplayVersion") as string;
            var evidence = $"Case: {name}\nPrimary executable hash: {UpdateInstaller.Hash(target)}\nRegistered version: {registeredVersion}\nOriginal exception identity retained: {ReferenceEquals(failure, expected)}\nException HResult: {failure?.HResult:X8}\n{failure}";
            File.WriteAllText(Path.Combine(root, "evidence.txt"), evidence);
            Check(DataHashes().SequenceEqual(dataBefore), "Account, credential, settings and session contents and file list must be unchanged.");
            if (name == "success") {
                Check(failure == null && launched && UpdateInstaller.Hash(target) == hash && registeredVersion == version, "Successful update installs and registers the new executable.");
            } else if (name == "changed-before-install") {
                Check(failure is IOException && !launched && File.ReadAllText(target) == "external before installation" && registeredVersion == OldVersion, "Initial concurrent replacement is preserved.");
            } else if (name is "program-permanent-lock" or "concurrent-program") {
                Check(failure?.InnerException is AggregateException aggregate && aggregate.InnerExceptions.Contains(expected), "Partial rollback preserves original and rollback errors.");
                Check(registeredVersion == version, "Do not register the old version when its executable was not restored.");
                Check(name == "concurrent-program" ? File.ReadAllText(target) == "external after installation" : UpdateInstaller.Hash(target) == hash, "Do not overwrite an externally changed or locked program.");
                Check(UpdateInstaller.Hash(Path.Combine(payload, "installed-backup", Path.GetFileName(target))) == oldHash, "Retain the complete old executable for recovery.");
            } else {
                Check(UpdateInstaller.Hash(target) == oldHash, "Failed update restores the old executable.");
                Check(registeredVersion == (name == "concurrent-registration" ? "99.0.0.0" : OldVersion), "Rollback restores version registration unless externally modified.");
                Check((string?)registration.GetValue("DisplayIcon") == target && (string?)registration.GetValue("DisplayName") == "Old synthetic installation", "Restore registration fields with the executable.");
                Check(otherHash == null ? !File.Exists(other) : UpdateInstaller.Hash(other) == otherHash, "Preserve the original set of executable entrypoints.");
                Check(!File.Exists(Path.Combine(install, ".star-migration.ini")), "Do not retain a failed migration marker.");
                if (name is "uninstaller-permanent-lock" or "legacy-uninstaller-lock") {
                    Check(failure?.InnerException is AggregateException aggregate && aggregate.InnerExceptions.Contains(expected), "Report incomplete rollback and retain both failures.");
                    Check(failure!.Message.Contains("未能恢复", StringComparison.Ordinal), "Incomplete rollback has an explicit Chinese message.");
                } else {
                    Check(UpdateInstaller.Hash(uninstaller) == oldUninstallerHash, "Restore the old uninstaller.");
                    if (name == "installer-failure") Check(!launched && failure is IOException && failure.Message.Contains("23", StringComparison.Ordinal), "Preserve installer failure code.");
                    else if (name == "invalid-payload") Check(!launched && failure is IOException, "Reject invalid payload before launching installer.");
                    else Check(ReferenceEquals(failure, expected), "Unexpected rollback exceptions must not be swallowed as expected startup failures.");
                }
            }
        } finally {
            await releaseLock; fileLock?.Dispose();
            foreach (var (key, value) in environment) Environment.SetEnvironmentVariable(key, value);
            registration.Dispose(); Registry.CurrentUser.DeleteSubKeyTree(keyName);
        }
        KeyValuePair<string, string>[] DataHashes() => Directory.GetFiles(data, "*", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(codex, "*", SearchOption.AllDirectories)).Order(StringComparer.Ordinal)
            .Select(path => KeyValuePair.Create(Path.GetRelativePath(root, path), UpdateInstaller.Hash(path))).ToArray();
    }
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
}
