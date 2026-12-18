using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed partial class AntigravityNetwork
{
    private const string InstallCli = "请先安装官方 Antigravity CLI（agy 1.5.22 或更高版本），或指定程序路径，以便授权和续期。";
    internal delegate Task<(int Code, string Output, string Error)> RunCommand(ProcessStartInfo start, CancellationToken ct);
    private static readonly SemaphoreSlim CliSlots = new(3);

    public static string? FindCli()
    {
        var configured = Environment.GetEnvironmentVariable("STAR_ANTIGRAVITY_CLI");
        if (!string.IsNullOrWhiteSpace(configured)) return Executable(configured);
        var windows = OperatingSystem.IsWindows();
        var installed = windows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Prepend(installed).Concat(windows ? [] : new[] { "/opt/homebrew/bin", "/usr/local/bin" });
        return directories.Where(Path.IsPathFullyQualified)
            .Select(dir => Executable(Path.Combine(dir, windows ? "agy.exe" : "agy"))).FirstOrDefault(p => p != null);
    }

    internal static string? Executable(string path)
    {
        path = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        if (OperatingSystem.IsWindows()) {
            if (!Path.GetFileName(path).Equals("agy.exe", StringComparison.OrdinalIgnoreCase)) return null;
        } else if (Path.GetFileName(path) != "agy" || (File.GetUnixFileMode(path) &
            (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) return null;
        return Path.GetFullPath(path);
    }

    private string RequireCli() => cliPath() ?? throw new AgException(InstallCli);

    private async Task<(AgCredential Credential, AgQuota[] Quotas)> ExecuteCliAsync(string binary, AgCredential? saved, CancellationToken ct)
    {
        await CliSlots.WaitAsync(ct);
        try {
            // Resolve the parent before creation (macOS temporary paths may use /var).
            var home = SecureFiles.ResolveStorageRoot(Path.Combine(Path.GetTempPath(), "star-agy-" + Guid.NewGuid().ToString("N")));
            SecureFiles.CreatePrivateDirectory(home);
            try {
                var version = await CommandAsync(binary, home, "--version", ct);
                var number = version.Output.Trim().Split('\n')[0].Trim().Replace("agy ", "").TrimStart('v').Split('-', '+', ' ')[0];
                if (version.Code != 0 || !Version.TryParse(number, out var parsed) || parsed < new Version(1, 5, 22))
                    throw new AgException(InstallCli);

                var profile = Path.Combine(home, ".gemini", "antigravity-cli");
                SecureFiles.CreatePrivateDirectory(profile);
                var path = Path.Combine(profile, "antigravity-oauth-token");
                if (saved != null) {
                    var bytes = AntigravityDesktop.SerializeCredential(saved, forCli: true);
                    try { SecureFiles.AtomicWrite(path, bytes); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                var result = await CommandAsync(binary, home, saved == null ? "login" : "usage", ct);
                AgQuota[] quotas = [];
                var error = result.Code != 0;
                if (!error && saved != null) {
                    try {
                        using var doc = JsonDocument.Parse(result.Output);
                        var root = doc.RootElement;
                        var command = Field(root, "command");
                        error = Text(root, "status") != "SUCCESS" || Text(command, "name")?.TrimStart('/') != "usage";
                        if (!error) quotas = ReadBuckets(Field(command, "data"));
                    } catch (JsonException) { error = true; }
                }
                SecureFiles.RejectLinks(path);
                AgCredential? current = null;
                if (File.Exists(path) && new FileInfo(path).Length is > 0 and <= 1024 * 1024) {
                    var data = await File.ReadAllBytesAsync(path, ct);
                    try { current = AntigravityDesktop.ParseCredential(data); }
                    finally { CryptographicOperations.ZeroMemory(data); }
                    if (saved != null) {
                        if (saved.Email.Length > 0 && current.Email.Length > 0 && !current.Email.Equals(saved.Email, StringComparison.OrdinalIgnoreCase))
                            throw new AgException("Antigravity 返回的邮箱与所选账号不一致，请重新授权。", true);
                        current = current with {
                            Email = saved.Email.Length > 0 ? saved.Email : current.Email,
                            ProjectId = saved.ProjectId, Name = saved.Name
                        };
                    }
                }
                if (error) {
                    var failure = KnownError(result.Output, result.Error) ?? new AgException(saved == null
                        ? "Antigravity 授权未完成，请重试。" : "无法获取官方额度，请检查网络或更新 Antigravity CLI。");
                    if (current != null && !Expired(current) && (current != saved || failure.RequiresVerification)) {
                        var confirmed = await VerifyIdentityAsync(current, ct);
                        if (failure.RequiresVerification && failure.VerificationUrl == null)
                            failure = await VerificationDetailsAsync(confirmed, failure, ct);
                        throw WithCredential(failure, confirmed);
                    }
                    throw failure;
                }
                if (current == null || Expired(current)) throw new AgException("未取得可用的 Antigravity 登录凭据，请重新授权。", true);
                return (current, quotas);
            } finally {
                SecureFiles.DeleteOwnedDirectory(Path.GetDirectoryName(home)!, home);
            }
        } catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException) {
            throw new AgException("无法运行 Antigravity CLI，请检查程序路径和临时目录权限。");
        } finally { CliSlots.Release(); }
    }

    private async Task<(int Code, string Output, string Error)> CommandAsync(string binary, string home, string command, CancellationToken ct)
    {
        var start = new ProcessStartInfo(binary) {
            WorkingDirectory = home, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(command);
        if (command == "usage") start.ArgumentList.Add("--json");
        var env = start.Environment;
        foreach (var name in new[] { "HOME", "USERPROFILE", "TMPDIR", "TEMP", "TMP" }) env[name] = home;
        env["GEMINI_HOME"] = Path.Combine(home, ".gemini");
        env["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        env["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        if (command != "login") env["AGY_CLI_NONINTERACTIVE_HEADLESS"] = "1";
        else env.Remove("AGY_CLI_NONINTERACTIVE_HEADLESS");
        foreach (var name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_APPLICATION_CREDENTIALS",
            "JETSKI_OAUTH_TOKEN", "ANTIGRAVITY_GEMINI_DIR", "ANTIGRAVITY_APP_DATA_DIR", "ANTIGRAVITY_USER_DATA_DIR",
            "AGY_ADC_AUTH", "GOOGLE_GEMINI_BASE_URL", "CLOUD_CODE_URL", "ANTIGRAVITY_CLOUD_CODE_URL_OVERRIDE" }) env.Remove(name);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(command switch { "login" => 300, "usage" => 30, _ => 8 }));
        try { return await run(start, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new AgException(command == "login" ? "浏览器授权超时，请重新授权。" : "Antigravity 查询超时，请检查网络后重试。");
        }
    }

    private static async Task<(int Code, string Output, string Error)> RunAsync(ProcessStartInfo start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new AgException(InstallCli);
        // Windows pipe reads can remain pending until the writer exits.
        using var cancellation = ct.Register(() => {
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        });
        try {
            child.StandardInput.Close();
            var output = BoundedTextAsync(child.StandardOutput, ct);
            var error = BoundedTextAsync(child.StandardError, ct);
            await Task.WhenAll(output, error, child.WaitForExitAsync(ct));
            ct.ThrowIfCancellationRequested();
            return (child.ExitCode, await output, await error);
        } finally {
            // Never terminate an external browser launched by agy login.
            if (!child.HasExited) {
                try { child.Kill(); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException) { }
            }
        }
    }

    private static async Task<string> BoundedTextAsync(StreamReader reader, CancellationToken ct)
    {
        const int limit = 256 * 1024;
        var output = new System.Text.StringBuilder();
        var buffer = new char[4096];
        while (true) {
            var length = await reader.ReadAsync(buffer, ct);
            if (length == 0) break;
            if (output.Length < limit) output.Append(buffer, 0, Math.Min(length, limit - output.Length));
        }
        return output.ToString();
    }
}
