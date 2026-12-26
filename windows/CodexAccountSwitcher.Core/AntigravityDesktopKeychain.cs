#if MACOS
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodexAccountSwitcher.Core;

// Access only Antigravity's generic password through normal Security APIs.
// Never pass a token through command-line arguments; retain its access policy.
internal static class AntigravityDesktopKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ItemNotFound = -25300;

    [DllImport(Security)] private static extern int SecItemUpdate(nint query, nint attributes);
    [DllImport(Security)] private static extern int SecItemAdd(nint attributes, nint result);
    [DllImport(Security)] private static extern int SecItemCopyMatching(nint query, out nint result);
    [DllImport(Core)] private static extern nint CFStringCreateWithCString(nint allocator, string value, uint encoding);
    [DllImport(Core)] private static extern nint CFDataCreate(nint allocator, byte[] value, nint length);
    [DllImport(Core)] private static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keys, nint values);
    [DllImport(Core)] private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);
    [DllImport(Core)] private static extern void CFRelease(nint value);
    [DllImport(Core)] private static extern nint CFDataGetLength(nint value);
    [DllImport(Core)] private static extern nint CFDataGetBytePtr(nint value);

    internal static byte[]? Read(bool silent = false)
    {
        var owned = new Stack<nint>();
        nint Keep(nint value) {
            if (value == 0) throw new AgException("无法读取 Antigravity 钥匙串登录信息。");
            owned.Push(value); return value;
        }
        nint security = 0, core = 0;
        byte[]? encoded = null;
        try {
            security = NativeLibrary.Load(Security); core = NativeLibrary.Load(Core);
            nint Key(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(security, name));
            var service = Keep(CFStringCreateWithCString(0, "gemini", 0x08000100));
            var account = Keep(CFStringCreateWithCString(0, "antigravity", 0x08000100));
            var query = Keep(CFDictionaryCreateMutable(0, 0, 0, 0));
            CFDictionarySetValue(query, Key("kSecClass"), Key("kSecClassGenericPassword"));
            CFDictionarySetValue(query, Key("kSecAttrService"), service);
            CFDictionarySetValue(query, Key("kSecAttrAccount"), account);
            CFDictionarySetValue(query, Key("kSecReturnData"), Marshal.ReadIntPtr(NativeLibrary.GetExport(core, "kCFBooleanTrue")));
            if (silent) CFDictionarySetValue(query, Key("kSecUseAuthenticationUI"), Key("kSecUseAuthenticationUIFail"));
            var status = SecItemCopyMatching(query, out var data);
            if (status == ItemNotFound) return null;
            if (status != 0) throw new AgException($"无法读取 Antigravity 登录信息，请检查钥匙串权限（错误 {status}）。");
            Keep(data);
            var length = CFDataGetLength(data);
            if (length is <= 0 or > 64 * 1024) throw new AgException("Antigravity 钥匙串登录信息格式异常，请重新授权。");
            encoded = new byte[(int)length];
            Marshal.Copy(CFDataGetBytePtr(data), encoded, 0, encoded.Length);
            return Decode(encoded);
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
            throw new AgException("无法访问 macOS 钥匙串，请检查系统版本及权限。");
        } finally {
            if (encoded != null) CryptographicOperations.ZeroMemory(encoded);
            while (owned.TryPop(out var value)) CFRelease(value);
            if (security != 0) NativeLibrary.Free(security);
            if (core != 0) NativeLibrary.Free(core);
        }
    }

    internal static byte[] Decode(byte[] value)
    {
        var prefix = "go-keyring-base64:"u8;
        if (!value.AsSpan().StartsWith(prefix)) return value.ToArray();
        var encoded = value.AsSpan(prefix.Length);
        var decoded = new byte[Base64.GetMaxDecodedFromUtf8Length(encoded.Length)];
        try {
            if (Base64.DecodeFromUtf8(encoded, decoded, out var consumed, out var written) != System.Buffers.OperationStatus.Done || consumed != encoded.Length)
                throw new AgException("Antigravity 钥匙串登录信息编码异常，请重新授权。");
            return decoded.AsSpan(0, written).ToArray();
        } finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    internal static void Write(byte[] payload)
    {
        var prefix = "go-keyring-base64:"u8;
        var encoded = new byte[prefix.Length + Base64.GetMaxEncodedToUtf8Length(payload.Length)];
        prefix.CopyTo(encoded);
        Base64.EncodeToUtf8(payload, encoded.AsSpan(prefix.Length), out _, out _);

        var owned = new Stack<nint>();
        nint Keep(nint value) {
            if (value == 0) throw new AgException("无法创建钥匙串登录信息，请稍后重试。");
            owned.Push(value);
            return value;
        }

        nint framework = 0;
        try {
            framework = NativeLibrary.Load(Security);
            nint Key(string symbol) => Marshal.ReadIntPtr(NativeLibrary.GetExport(framework, symbol));
            var service = Keep(CFStringCreateWithCString(0, "gemini", 0x08000100));
            var account = Keep(CFStringCreateWithCString(0, "antigravity", 0x08000100));
            var data = Keep(CFDataCreate(0, encoded, encoded.Length));
            // Null callbacks mean these dictionaries borrow the values kept above.
            var query = Keep(CFDictionaryCreateMutable(0, 0, 0, 0));
            CFDictionarySetValue(query, Key("kSecClass"), Key("kSecClassGenericPassword"));
            CFDictionarySetValue(query, Key("kSecAttrService"), service);
            CFDictionarySetValue(query, Key("kSecAttrAccount"), account);
            var changes = Keep(CFDictionaryCreateMutable(0, 0, 0, 0));
            CFDictionarySetValue(changes, Key("kSecValueData"), data);
            var status = SecItemUpdate(query, changes);
            if (status == ItemNotFound) {
                CFDictionarySetValue(query, Key("kSecValueData"), data);
                status = SecItemAdd(query, 0);
            }
            if (status != 0) throw new AgException($"无法写入 Antigravity 登录信息，请检查钥匙串权限（错误 {status}）。");
        } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
            throw new AgException("无法访问 macOS 钥匙串，请检查系统版本及权限。");
        } finally {
            CryptographicOperations.ZeroMemory(encoded);
            while (owned.TryPop(out var value)) CFRelease(value);
            if (framework != 0) NativeLibrary.Free(framework);
        }
    }
}
#endif
