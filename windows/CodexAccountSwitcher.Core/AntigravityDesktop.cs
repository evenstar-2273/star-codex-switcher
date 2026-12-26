using System.Globalization;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Antigravity 2.x desktop. Local import reads only its exact native credential
// entry or desktop fallback; the manager validates the identity with Google.
// Browser profiles and other clients' credential entries are never searched.
public sealed class AntigravityDesktop : IAgDesktop
{
    private const string SessionFile = "jetski-standalone-oauth-token";
    private const int MaxSessionBytes = 64 * 1024;
    private static readonly ConcurrentDictionary<string, Lock> Writes = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string directory;
    private readonly IAgDesktopHost host;
    public bool FileLoginOnly => host.FileLoginOnly;

    public AntigravityDesktop() : this(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        new AntigravityDesktopHost()) { }

    internal AntigravityDesktop(string home, IAgDesktopHost host)
    {
        if (!Path.IsPathFullyQualified(home)) throw new AgException("无法定位当前用户的主目录。");
        directory = Path.Combine(home, ".gemini");
        this.host = host;
    }

    // The CLI consumes the same token object, with an additional email hint.
    internal static byte[] SerializeCredential(AgCredential credential, bool forCli = false)
    {
        if (string.IsNullOrWhiteSpace(credential.RefreshToken))
            throw new AgException("登录信息不完整，请重新授权。", true);
        if (credential.ExpiresAt > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw new AgException("登录有效期异常，请重新授权。", true);
        var expires = DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, credential.ExpiresAt));
        var payload = new Dictionary<string, object> {
            ["token"] = new {
                access_token = credential.AccessToken,
                token_type = "Bearer",
                refresh_token = credential.RefreshToken,
                expiry = expires.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
            },
            ["auth_method"] = "consumer"
        };
        if (!string.IsNullOrWhiteSpace(credential.IdToken)) payload["id_token"] = credential.IdToken;
        if (forCli && !string.IsNullOrWhiteSpace(credential.Email)) payload["id_token_email"] = credential.Email;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length <= MaxSessionBytes) return bytes;
        CryptographicOperations.ZeroMemory(bytes);
        throw new AgException("登录信息过长，请重新授权。", true);
    }

    internal static AgCredential ParseCredential(byte[] data)
    {
        static string Text(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString()!.Trim() : "";

        const string invalid = "未找到可用的 Antigravity 登录信息，请重新授权。";
        if (data.Length is 0 or > MaxSessionBytes) throw new AgException(invalid);
        try {
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12 });
            var payload = document.RootElement;
            if (Text(payload, "auth_method") is not ("" or "consumer"))
                throw new AgException("目前仅支持使用 Google 账号登录的 Antigravity，请使用浏览器授权。");
            if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("token", out var token))
                throw new AgException(invalid);
            var refresh = Text(token, "refresh_token");
            if (refresh.Length == 0) throw new AgException(invalid);
            var expires = DateTimeOffset.TryParse(Text(token, "expiry"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var expiry) ? expiry.ToUnixTimeSeconds() : 0;
            var idToken = Text(payload, "id_token");
            return new AgCredential(Text(payload, "id_token_email"), Text(token, "access_token"), refresh, expires,
                IdToken: idToken.Length == 0 ? null : idToken);
        } catch (JsonException) { throw new AgException(invalid); }
    }

    public AgCredential? ObserveActive()
    {
        var data = host.ObserveActive(directory);
        if (data == null) return null;
        try { return ParseCredential(data); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public async Task<AgCredential> ReadLocalAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(directory, SessionFile);
        try {
            var system = host.ReadLocal(directory);
            if (system != null) {
                try { ct.ThrowIfCancellationRequested(); return ParseCredential(system); }
                finally { CryptographicOperations.ZeroMemory(system); }
            }
            SecureFiles.RejectLinks(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = file.Length;
            if (length is 0 or > MaxSessionBytes)
                throw new AgException("Antigravity 本地登录文件异常，请使用浏览器授权。");
            var data = new byte[(int)length];
            try {
                await file.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                return ParseCredential(data);
            } finally { CryptographicOperations.ZeroMemory(data); }
        } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
            throw new AgException("没有找到可导入的 Antigravity 桌面登录文件，请使用浏览器授权。");
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new AgException("无法读取 Antigravity 本地登录文件，请检查权限或使用浏览器授权。");
        }
    }

    public Task SwitchAsync(AgCredential credential, CancellationToken ct) =>
        Task.Run(() => SwitchCoreAsync(credential, false, ct), ct);
    public Task SwitchKeepingWindowsAsync(AgCredential credential, CancellationToken ct) =>
        Task.Run(() => SwitchCoreAsync(credential, true, ct), ct);

    private async Task SwitchCoreAsync(AgCredential credential, bool keep, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credential.Email) || string.IsNullOrWhiteSpace(credential.AccessToken) ||
            credential.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new AgException("登录信息已过期或不完整，请先刷新或重新授权。", true);

        var payload = SerializeCredential(credential);
        try {
            var path = Path.Combine(directory, SessionFile);
            SecureFiles.RejectLinks(path);
            var previous = new FileInfo(path);
            if (Directory.Exists(path) || previous.Exists && (previous.IsReadOnly || previous.Length > MaxSessionBytes))
                throw new AgException("Antigravity 桌面登录文件无法写入，请检查文件权限。");
            host.Prepare(directory, payload, credential.Email);
            ct.ThrowIfCancellationRequested();
            if (keep && FileLoginOnly) throw new AgException("独立登录需要重启 Antigravity，请改用重启切换。");
            var reload = keep ? await host.CaptureReloadAsync(ct).ConfigureAwait(false) : null;
            if (!keep) await host.CloseAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // Once committing, publish both stores and restart even if the UI
            // goes away. Do not leave an older file for the next startup.
            await PublishAndOpenAsync(path, payload, credential, reload).ConfigureAwait(false);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new AgException("无法更新 Antigravity 桌面登录文件，请检查目录权限并重试。");
        } finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private async Task PublishAndOpenAsync(string path, byte[] payload, AgCredential credential, Func<Task<bool>>? reload)
    {
        SecureFiles.RejectLinks(path);
        if (!Directory.Exists(directory)) SecureFiles.CreatePrivateDirectory(directory);
        var previous = File.Exists(path) ? ReadPrevious(path) : null;
        try {
            if (!ReplaceFile(path, previous, payload))
                throw new AgException("Antigravity 登录文件已被客户端更新，请重新切换。");
            var launching = false;
            try {
                host.Publish(payload);
                launching = true;
                if (reload == null) await host.OpenAsync(CancellationToken.None).ConfigureAwait(false);
                else if (!await reload().ConfigureAwait(false)) throw new IOException();
            } catch {
                // Only a committed native login remains valid on manual launch.
                // File-based login depends on the environment of this launch.
                if (launching && reload != null)
                    throw new AgException("登录信息已写入，窗口已保留。后台服务重载未确认，请手动重启 Antigravity 使登录生效。", updated: credential);
                if (launching && !FileLoginOnly)
                    throw new AgException("登录信息已写入，未能自动启动 Antigravity，请手动打开。", updated: credential);
                // Only revert the file we wrote. Never overwrite a newer login
                // made externally while the store or desktop was starting.
                SecureFiles.RejectLinks(path);
                ReplaceFile(path, payload, previous);
                if (launching)
                    throw new AgException("Antigravity 独立登录启动失败，请通过切换器重试。");
                throw;
            }
        } finally { if (previous != null) CryptographicOperations.ZeroMemory(previous); }
    }

    private static byte[] ReadPrevious(string path)
    {
        using var file = File.OpenRead(path);
        var length = file.Length;
        if (length > MaxSessionBytes) throw new AgException("桌面登录文件异常，未覆盖现有登录。");
        var bytes = new byte[(int)length];
        try { file.ReadExactly(bytes); }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        return bytes;
    }

    internal static bool ReplaceFile(string path, byte[]? expected, byte[]? replacement)
    {
        lock (Writes.GetOrAdd(Path.GetFullPath(path), _ => new Lock())) {
            SecureFiles.RejectLinks(path);
            byte[]? current;
            try { current = ReadPrevious(path); }
            catch (FileNotFoundException) { current = null; }
            catch (DirectoryNotFoundException) { current = null; }
            try {
                if (current == null ? expected != null : expected == null || !current.AsSpan().SequenceEqual(expected)) return false;
                if (replacement == null) { if (current != null) File.Delete(path); }
                else SecureFiles.AtomicWrite(path, replacement);
                return true;
            } finally { if (current != null) CryptographicOperations.ZeroMemory(current); }
        }
    }
}

internal interface IAgDesktopHost : IDesktopOperations
{
    bool FileLoginOnly { get; }
    byte[]? ReadLocal(string directory) => null;
    byte[]? ObserveActive(string directory) => ReadLocal(directory);
    void Prepare(string directory, byte[] payload, string email);
    Task<Func<Task<bool>>?> CaptureReloadAsync(CancellationToken ct) =>
        throw new AgException("无法确认后台服务，请改用重启切换。");
    void Publish(byte[] payload);
}
