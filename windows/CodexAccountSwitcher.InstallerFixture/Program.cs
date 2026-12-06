using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

// A small, deterministic installer used only by isolated rollback fault tests.
var configPath = Environment.GetEnvironmentVariable("STAR_INSTALLER_FIXTURE_CONFIG")
    ?? throw new InvalidOperationException("Isolated fixture configuration required.");
using var config = JsonDocument.Parse(File.ReadAllText(configPath));
var root = Path.GetFullPath(config.RootElement.GetProperty("root").GetString()!);
var keyName = config.RootElement.GetProperty("registryKey").GetString()!;
if (!keyName.StartsWith(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\StarCodexInstallerTest-", StringComparison.Ordinal)
    || !Path.GetFullPath(Environment.ProcessPath!).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Fixture must use its own directory and test registration.");
var installArgument = Array.FindIndex(args, item => item.StartsWith("/D=", StringComparison.Ordinal));
var targetDirectory = installArgument < 0 ? "" : Path.GetFullPath(string.Join(" ", args[installArgument..])[3..]);
if (targetDirectory != Path.Combine(root, "安装 程序")) throw new InvalidOperationException("Unexpected fixture installation path.");
File.Copy(Environment.ProcessPath!, Path.Combine(targetDirectory, "StarCodexSwitcher.exe"), true);
File.WriteAllText(Path.Combine(targetDirectory, "Uninstall.exe"), "new synthetic uninstaller");
File.WriteAllText(Path.Combine(targetDirectory, ".star-migration.ini"), "synthetic migration marker");
using var key = Registry.CurrentUser.OpenSubKey(keyName, writable: true)
    ?? throw new InvalidOperationException("Test registration missing.");
key.SetValue("DisplayVersion", FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).FileVersion!);
key.SetValue("DisplayName", "New synthetic installation");
key.SetValue("DisplayIcon", Path.Combine(targetDirectory, "StarCodexSwitcher.exe"));
return config.RootElement.TryGetProperty("exitCode", out var exitCode) ? exitCode.GetInt32() : 0;
