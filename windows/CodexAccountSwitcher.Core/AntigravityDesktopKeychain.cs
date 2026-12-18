#if MACOS
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodexAccountSwitcher.Core;

// Update only the application's generic password. Never read the keychain or
// pass a token through command-line arguments. Keep the existing access policy.
internal static class AntigravityDesktopKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ItemNotFound = -25300;

    [DllImport(Security)] private static extern int SecItemUpdate(nint query, nint attributes);
    [DllImport(Security)] private static extern int SecItemAdd(nint attributes, nint result);
    [DllImport(Core)] private static extern nint CFStringCreateWithCString(nint allocator, string value, uint encoding);
    [DllImport(Core)] private static extern nint CFDataCreate(nint allocator, byte[] value, nint length);
    [DllImport(Core)] private static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keys, nint values);
    [DllImport(Core)] private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);
    [DllImport(Core)] private static extern void CFRelease(nint value);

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
