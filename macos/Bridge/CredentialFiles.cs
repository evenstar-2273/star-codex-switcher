using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

internal static class CredentialFiles
{
    // Route non-file credentials to the same Swift Security-framework code used
    // by AccountStore. Tokens travel only through owned stdin/stdout pipes.
    private static bool UsesKeychain(string path) {
        SecureFiles.RejectLinks(path);
        if (Path.GetFileName(path) != "auth.json") return false;
        var config = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "config.toml");
        SecureFiles.RejectLinks(config); if (!File.Exists(config)) return false;
        if (new FileInfo(config).Length > 1024 * 1024) throw new IOException("Codex 配置过大，请检查后重试。");
        foreach (var raw in File.ReadLines(config)) {
            var line = raw.Trim(); if (line.StartsWith('[')) break;
            if (Regex.IsMatch(line, "^cli_auth_credentials_store\\s*="))
                return !Regex.IsMatch(line, "^cli_auth_credentials_store\\s*=\\s*(['\"])file\\1\\s*(?:#.*)?$");
        }
        return false;
    }
    internal static bool Exists(string path) => UsesKeychain(path) ? Invoke("read", path).TryGetProperty("bytes", out _) : File.Exists(path);
    internal static byte[] Read(string path) {
        if (UsesKeychain(path)) {
            var result = Invoke("read", path);
            if (result.TryGetProperty("bytes", out var bytes)) return Convert.FromBase64String(bytes.GetString()!);
            throw new IOException("当前没有 Codex 登录，请先登录或添加账号。");
        }
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) throw new IOException("登录文件缺失或过大，请重新添加账号。");
        return File.ReadAllBytes(path);
    }
    internal static void Write(string path, byte[] bytes) {
        if (UsesKeychain(path)) Invoke("write", path, bytes); else SecureFiles.AtomicWrite(path, bytes);
    }
    internal static void Delete(string path) {
        if (UsesKeychain(path)) Invoke("delete", path); else File.Delete(path);
    }
    private static JsonElement Invoke(string operation, string path, byte[]? bytes = null) {
        var executable = Path.Combine(AppContext.BaseDirectory, "SwitcherHost");
        if (!File.Exists(executable)) throw new IOException("账号运行组件缺失，请重新安装应用。");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--credential-store");
        using var process = Process.Start(start) ?? throw new IOException("无法访问系统钥匙串。");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.WriteLine(JsonSerializer.Serialize(new { operation, home = Path.GetDirectoryName(Path.GetFullPath(path)), bytes = bytes == null ? null : Convert.ToBase64String(bytes) }));
        process.StandardInput.Close();
        if (!process.WaitForExit(60_000)) { process.Kill(); throw new IOException("访问系统钥匙串超时，请在系统提示中允许访问后重试。"); }
        if (process.ExitCode != 0) throw new IOException("无法访问系统钥匙串，请检查系统授权后重试。");
        using var document = JsonDocument.Parse(output.GetAwaiter().GetResult());
        var result = document.RootElement.Clone();
        _ = error.GetAwaiter().GetResult();
        if (result.TryGetProperty("error", out var failure)) throw new IOException(failure.GetString());
        return result;
    }
}
