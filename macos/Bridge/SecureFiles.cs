using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CodexAccountSwitcher.Core;

// macOS implementation of the same storage contract. Only the configured root
// follows aliases; every path inside the fixed private store rejects symlinks.
public static class SecureFiles
{
    [DllImport("libc", SetLastError = true)] private static extern IntPtr realpath(string path, IntPtr resolved);
    [DllImport("libc")] private static extern void free(IntPtr pointer);
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileModeBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static string ResolveStorageRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new IOException("账号存储目录不能为空。");
        var current = Path.GetFullPath(path); var missing = new Stack<string>();
        while (!Directory.Exists(current)) {
            if (File.Exists(current) || new DirectoryInfo(current).LinkTarget != null)
                throw new IOException("账号目录无效或目录链接已失效，请检查目录。");
            missing.Push(Path.GetFileName(current));
            current = Path.GetDirectoryName(current) ?? throw new IOException("无法解析账号目录。");
        }
        var pointer = realpath(current, IntPtr.Zero);
        if (pointer == IntPtr.Zero) throw new IOException("无法解析账号目录，请检查权限。", new Win32Exception(Marshal.GetLastPInvokeError()));
        try { current = Marshal.PtrToStringUTF8(pointer)!; } finally { free(pointer); }
        foreach (var component in missing) current = Path.Combine(current, component);
        current = Path.TrimEndingDirectorySeparator(current);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var broadRoots = new[] { "/", home, Path.GetTempPath(), Path.Combine(home, "Library"), Path.Combine(home, "Library", "Application Support") };
        if (broadRoots.Any(candidate => PhysicalExisting(candidate) == current))
            throw new IOException("请选择专门用于账号存储的目录。");
        RejectLinks(current); return current;
    }
    private static string PhysicalExisting(string path) {
        var pointer = realpath(path, IntPtr.Zero);
        if (pointer == IntPtr.Zero) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try { return Path.TrimEndingDirectorySeparator(Marshal.PtrToStringUTF8(pointer)!); } finally { free(pointer); }
    }
    public static void RejectLinks(string path)
    {
        for (var node = Path.GetFullPath(path); !string.IsNullOrEmpty(node); node = Path.GetDirectoryName(node)) {
            if (new FileInfo(node).LinkTarget != null || new DirectoryInfo(node).LinkTarget != null)
                throw new IOException("账号存储内部不能使用符号链接。");
        }
    }
    public static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此组件仅用于 macOS。");
        RejectLinks(path); Directory.CreateDirectory(path, DirectoryMode); File.SetUnixFileMode(path, DirectoryMode);
    }
    public static void AtomicWrite(string destination, byte[] bytes)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此组件仅用于 macOS。");
        RejectLinks(destination);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        if (!Directory.Exists(directory)) CreatePrivateDirectory(directory);
        var temporary = Path.Combine(directory, ".switcher-" + Guid.NewGuid().ToString("N") + ".tmp");
        try {
            using (var stream = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, Options = FileOptions.WriteThrough, UnixCreateMode = FileModeBits })) {
                stream.Write(bytes); stream.Flush(true);
            }
            RejectLinks(destination); File.Move(temporary, destination, true);
        } finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static void DeleteOwnedDirectory(string root, string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + '/', StringComparison.Ordinal))
            throw new IOException("清理路径不属于账号存储目录。");
        RejectLinks(full); if (!Directory.Exists(full)) return;
        CheckTree(full); Directory.Delete(full, true);
    }
    private static void CheckTree(string path)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(path)) {
            RejectLinks(child); if (Directory.Exists(child)) CheckTree(child);
        }
    }
}
