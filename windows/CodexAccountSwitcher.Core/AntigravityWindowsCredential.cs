#if !MACOS
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexAccountSwitcher.Core;

// Adapted from Cockpit's antigravity_credential.rs. See docs/antigravity-compatibility.md.
// Only the two Antigravity credential entries are accessed through Windows APIs.
internal static class AntigravityWindowsCredential
{
    internal const string Legacy = "antigravity";
    internal const string Unified = "antigravity-unified";
    private const int MaxCredentialBytes = 5 * 512;
    private const string Invalid = "Antigravity 统一登录信息不完整，请先在桌面版登录后重试切换。";

    internal static bool IsUnified(string directory)
    {
        var marker = Path.Combine(directory, "antigravity-unified-session");
        SecureFiles.RejectLinks(marker);
        try {
            var attributes = File.GetAttributes(marker);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new AgException("Antigravity 统一登录标识异常，未更改现有登录。");
            return true;
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void CheckSize(int size)
    {
        if (size is <= 0 or > MaxCredentialBytes)
            throw new AgException("Antigravity 登录信息超出 Windows 凭据管理器容量，未更改现有登录。");
    }

    private static string? CliPath(string directory)
    {
        var cli = Path.Combine(directory, "antigravity-cli");
        SecureFiles.RejectLinks(cli);
        try {
            if ((File.GetAttributes(cli) & FileAttributes.Directory) == 0) return null;
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        var path = Path.Combine(cli, "antigravity-oauth-token");
        SecureFiles.RejectLinks(path);
        return path;
    }

    internal static bool Preflight(string directory, byte[] payload, string email, Func<string, byte[]?>? read = null)
    {
        CheckSize(payload.Length);
        var cli = CliPath(directory);
        if (cli != null) Clear(ReadFile(cli));
        var unified = IsUnified(directory);
        if (!unified) return false;
        var previous = (read ?? Read)(Unified);
        try { Clear(Merge(previous, payload, email)); }
        finally { Clear(previous); }
        return true;
    }

    internal static byte[] Merge(byte[]? previous, byte[] replacement, string email)
    {
        if (previous == null || !AntigravityExchange.EmailValid(email)) throw new AgException(Invalid);
        try {
            if (JsonNode.Parse(previous) is not JsonObject current || current["token"] is not JsonObject token ||
                current.ContainsKey("auth_method") && current["auth_method"]?.GetValue<string>() != "consumer")
                throw new AgException(Invalid);
            if (JsonNode.Parse(replacement) is not JsonObject next || next["token"] is not JsonObject nextToken)
                throw new AgException(Invalid);
            foreach (var key in new[] { "access_token", "refresh_token", "token_type", "expiry" })
                token[key] = nextToken[key]?.DeepClone() ?? throw new AgException(Invalid);
            if (token.ContainsKey("expires_in")) {
                var expiry = DateTimeOffset.Parse(nextToken["expiry"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
                token["expires_in"] = Math.Max(0, expiry.ToUnixTimeSeconds() - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            current["id_token_email"] = email;
            current["id_token"] = next["id_token"]?.DeepClone();
            var result = JsonSerializer.SerializeToUtf8Bytes(current);
            try { CheckSize(result.Length); return result; }
            catch { Clear(result); throw; }
        } catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) {
            throw new AgException(Invalid);
        }
    }

    internal static void Publish(string directory, byte[] payload, string email, bool expectedUnified,
        Func<string, byte[]?>? read = null, Action<string, byte[]>? write = null)
    {
        read ??= Read; write ??= Write;
        CheckSize(payload.Length);
        if (expectedUnified != IsUnified(directory))
            throw new AgException("Antigravity 登录方式已发生变化，请重新切换。");
        if (!expectedUnified) { SyncCliAndLegacy(directory, payload, write); return; }
        var previous = read(Unified);
        byte[]? replacement = null;
        try {
            replacement = Merge(previous, payload, email);
            if (!Matches(read(Unified), previous!)) throw new AgException("Antigravity 统一登录已被客户端更新，请重新切换。");
            write(Unified, replacement);
            try {
                if (!Matches(read(Unified), replacement)) throw new AgException("Antigravity 统一登录校验未通过，请重试切换。");
                SyncCliAndLegacy(directory, payload, write);
            } catch (Exception original) {
                try { if (Matches(read(Unified), replacement)) write(Unified, previous!); }
                catch { throw new AgException("切换未完成，恢复 Antigravity 统一登录也失败，请关闭桌面版后重试。" + Failure(original)); }
                throw;
            }
        } finally { Clear(previous); Clear(replacement); }
    }

    private static void SyncCliAndLegacy(string directory, byte[] payload, Action<string, byte[]> write)
    {
        var cli = CliPath(directory);
        var previous = cli == null ? null : ReadFile(cli);
        var wrote = false;
        try {
            if (cli != null) {
                if (!AntigravityDesktop.ReplaceFile(cli, previous, payload))
                    throw new AgException("Antigravity CLI 登录已被客户端更新，请重新切换。");
                wrote = true;
            }
            // This is the last commit. A failed native write leaves its old value intact.
            write(Legacy, payload);
        } catch (Exception original) {
            if (wrote) {
                try {
                    AntigravityDesktop.ReplaceFile(cli!, payload, previous);
                } catch { throw new AgException("切换未完成，恢复 Antigravity CLI 登录也失败，请关闭客户端后重试。" + Failure(original)); }
            }
            throw;
        } finally { Clear(previous); }
    }

    private static string Failure(Exception ex) => ex is AgException ? " " + ex.Message : "";
    internal static byte[]? ReadDesktop(string directory, Func<string, byte[]?>? read = null)
    {
        read ??= Read;
        if (IsUnified(directory))
            return read(Unified) ?? throw new AgException("Antigravity 统一登录已退出，请使用浏览器授权。");
        return read(Legacy);
    }
    private static bool Matches(byte[]? actual, byte[] expected)
    {
        try { return actual != null && actual.AsSpan().SequenceEqual(expected); }
        finally { Clear(actual); }
    }

    private static byte[]? ReadFile(string path)
    {
        SecureFiles.RejectLinks(path);
        try {
            using var file = File.OpenRead(path);
            if (file.Length > 64 * 1024) throw new AgException("Antigravity CLI 登录文件异常，未更改现有登录。");
            var value = new byte[(int)file.Length];
            try { file.ReadExactly(value); return value; }
            catch { Clear(value); throw; }
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
    private static void Clear(byte[]? value) { if (value != null) CryptographicOperations.ZeroMemory(value); }

    private static string Target(string user) => user is Legacy or Unified
        ? "gemini:" + user : throw new ArgumentException("无效的 Antigravity 凭据目标。");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string Target;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, Alias;
        public string User;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredReadW(string target, uint type, uint flags, out nint value);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredWriteW(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", ExactSpelling = true)] private static extern void CredFree(nint value);

    private static byte[]? Read(string user)
    {
        if (!CredReadW(Target(user), 1, 0, out var pointer)) {
            var code = Marshal.GetLastPInvokeError();
            if (code == 1168) return null;
            throw new AgException($"Windows 无法读取 Antigravity 登录信息（错误 {code}）。");
        }
        try {
            var entry = Marshal.PtrToStructure<Credential>(pointer);
            if (entry.BlobSize > MaxCredentialBytes) throw new AgException(Invalid);
            var result = new byte[(int)entry.BlobSize];
            Marshal.Copy(entry.Blob, result, 0, result.Length);
            return result;
        } finally { CredFree(pointer); }
    }

    private static void Write(string user, byte[] payload)
    {
        CheckSize(payload.Length);
        var pinned = GCHandle.Alloc(payload, GCHandleType.Pinned);
        try {
            var entry = new Credential { Type = 1, Target = Target(user), User = user, Persist = 2,
                BlobSize = (uint)payload.Length, Blob = pinned.AddrOfPinnedObject() };
            if (!CredWriteW(ref entry, 0)) {
                var code = Marshal.GetLastPInvokeError();
                throw new AgException(code == 8 ? "Windows 凭据管理器空间不足，未能切换账号。"
                    : $"Windows 无法保存 Antigravity 登录信息（错误 {code}）。");
            }
        } finally { pinned.Free(); }
    }
}
#endif
