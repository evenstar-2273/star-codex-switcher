namespace CodexAccountSwitcher.Core;

// File-backed on Windows; macOS links its official file/Keychain adapter.
internal static class CredentialFiles
{
    internal static bool Exists(string path) { SecureFiles.RejectLinks(path); return File.Exists(path); }
    internal static byte[] Read(string path) {
        SecureFiles.RejectLinks(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) throw new IOException("登录文件缺失或过大，请重新添加账号。");
        return File.ReadAllBytes(path);
    }
    internal static void Write(string path, byte[] bytes) => SecureFiles.AtomicWrite(path, bytes);
    internal static void Delete(string path) { SecureFiles.RejectLinks(path); File.Delete(path); }
}
