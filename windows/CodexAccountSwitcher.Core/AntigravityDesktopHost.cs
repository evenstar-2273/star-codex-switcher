using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexAccountSwitcher.Core;

// Only operate on the standalone desktop application. In particular, never
// close an IDE, a CLI, or an unrelated Electron process by name alone.
internal sealed class AntigravityDesktopHost : IAgDesktopHost
{
    private string installation = "";
    private const string NotFound = "找不到 Antigravity 桌面版，请先安装 2.0 或更高版本。";
    private const string CloseFailed = "Antigravity 未正常退出，请保存工作并手动退出后重试。";
    private const string FileStorage = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";

    internal static ProcessStartInfo LaunchInfo(string path, string home, bool fileLoginOnly)
    {
#if MACOS
        var start = new ProcessStartInfo("/usr/bin/open") {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-n");
        start.ArgumentList.Add("-a");
        start.ArgumentList.Add(path);
#else
        var start = new ProcessStartInfo(path) {
            WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add("--reuse-window");
        start.Environment["USERPROFILE"] = home;
#endif
        // Don't inherit the launching shell's CLI token, account profile or
        // instance path. We just wrote the default desktop login at this home.
        foreach (var key in new[] { "JETSKI_OAUTH_TOKEN", "ANTIGRAVITY_GEMINI_DIR", "ANTIGRAVITY_APP_DATA_DIR",
            "ANTIGRAVITY_USER_DATA_DIR", "GEMINI_HOME", FileStorage }) start.Environment.Remove(key);
        if (fileLoginOnly) start.Environment[FileStorage] = "1";
        return start;
    }

#if MACOS
    public bool FileLoginOnly => false;

    public void Prepare(string directory, int payloadSize)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] roots = ["/Applications", Path.Combine(home, "Applications")];
        installation = roots.Select(root => Path.Combine(root, "Antigravity.app"))
            .FirstOrDefault(bundle => File.Exists(Path.Combine(bundle, "Contents/MacOS/Antigravity")) ||
                File.Exists(Path.Combine(bundle, "Contents/MacOS/Electron"))) ?? throw new AgException(NotFound);
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        // Ask AppKit to terminate normally so that unsaved changes can veto
        // the request. The bundle path is an argument, never source code.
        const string quit = """
            ObjC.import('AppKit');
            function apps() { return $.NSRunningApplication.runningApplicationsWithBundleIdentifier('com.google.antigravity'); }
            function run(argv) {
                var bundle = $.NSBundle.bundleWithPath(argv[0]);
                var version = ObjC.unwrap(bundle.objectForInfoDictionaryKey('CFBundleShortVersionString'));
                if (ObjC.unwrap(bundle.bundleIdentifier) !== 'com.google.antigravity' || parseInt(version, 10) < 2)
                    return 'unsupported';
                var active = apps();
                if (active.count > 1) throw Error('busy');
                if (active.count && ObjC.unwrap(active.objectAtIndex(0).bundleURL.path) !== argv[0]) throw Error('busy');
                if (active.count) active.objectAtIndex(0).terminate;
                for (var n = 0; n < 60 && apps().count; ++n) { delay(0.2); }
                if (apps().count) throw Error('busy');
            }
            """;
        await RunAsync(Script(quit, installation), cancellationToken);
    }

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await RunAsync(LaunchInfo(installation, home, FileLoginOnly), cancellationToken);
        // open(1) can return success even when the app immediately exits.
        const string ready = """
            ObjC.import('AppKit');
            function run(argv) {
                for (var n = 0; n < 50; ++n) {
                    delay(0.2);
                    var apps = $.NSRunningApplication.runningApplicationsWithBundleIdentifier('com.google.antigravity');
                    for (var i = 0; i < apps.count; ++i) {
                        var app = apps.objectAtIndex(i);
                        if (ObjC.unwrap(app.bundleURL.path) === argv[0]) return;
                    }
                }
                throw Error('not started');
            }
            """;
        await RunAsync(Script(ready, installation), cancellationToken);
    }

    private static ProcessStartInfo Script(string source, string path) => new("/usr/bin/osascript") {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "-l", "JavaScript", "-e", source, path }
    };

    private static async Task RunAsync(ProcessStartInfo start, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        try {
            using var process = Process.Start(start) ?? throw new AgException(CloseFailed);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) {
                if (!process.HasExited) process.Kill(); // Only the helper process.
                throw;
            }
            if (process.ExitCode != 0) throw new AgException(CloseFailed);
            if ((await process.StandardOutput.ReadToEndAsync(ct)).Trim() == "unsupported")
                throw new AgException(NotFound);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is Win32Exception or IOException or OperationCanceledException or InvalidOperationException) {
            throw new AgException(CloseFailed);
        }
    }

    public void Publish(byte[] payload) => AntigravityDesktopKeychain.Write(payload);
#else
    private string geminiDirectory = "";
    public bool FileLoginOnly { get; private set; }

    private static IEnumerable<string> Candidates()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }) {
            var root = Environment.GetFolderPath(folder);
            if (!Path.IsPathFullyQualified(root)) continue;
            if (folder == Environment.SpecialFolder.LocalApplicationData) root = Path.Combine(root, "Programs");
            foreach (var name in new[] { "Antigravity.exe", "Electron.exe" })
                yield return Path.Combine(root, "Antigravity", name);
        }
    }

    public void Prepare(string directory, int payloadSize)
    {
        var installed = Candidates().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (installed.Length == 0) throw new AgException(NotFound);
        var running = installed.Where(path => Running(path)).ToArray();
        if (running.Length > 1) throw new AgException("有多个 Antigravity 桌面版正在运行，请先退出后重试。");
        installation = running.FirstOrDefault() ?? installed[0];
        if (FileVersionInfo.GetVersionInfo(installation).ProductMajorPart == 1) throw new AgException(NotFound);
        // A unified sign-in also belongs to other Google clients. Never overwrite
        // it. For this launch use the desktop's supported file-based login only.
        geminiDirectory = directory;
        FileLoginOnly = RequiresFileLogin(directory, payloadSize);
        if (FileLoginOnly) {
            var server = Path.Combine(Path.GetDirectoryName(installation)!, "resources", "bin", "language_server.exe");
            if (File.Exists(server)) {
                using var file = File.OpenRead(server);
                if (SupportsFileStorage(file)) return;
            }
            throw new AgException("此版本不支持独立登录，请升级 Antigravity 桌面版后重试。");
        }
    }

    internal static bool RequiresFileLogin(string directory, int payloadSize)
    {
        var marker = Path.Combine(directory, "antigravity-unified-session");
        SecureFiles.RejectLinks(marker);
        try {
            // Distinguish a missing marker from an inaccessible or invalid one.
            var attributes = File.GetAttributes(marker);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new AgException("Antigravity 统一登录标识异常，未更改现有登录。");
            return true;
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            return payloadSize > 5 * 512; // CRED_MAX_CREDENTIAL_BLOB_SIZE
        }
    }

    internal static bool SupportsFileStorage(Stream server)
    {
        var marker = System.Text.Encoding.ASCII.GetBytes(FileStorage);
        var buffer = new byte[65536];
        int kept = 0, read;
        while ((read = server.Read(buffer.AsSpan(kept))) > 0) {
            var block = buffer.AsSpan(0, kept + read);
            if (block.IndexOf(marker) >= 0) return true;
            kept = Math.Min(block.Length, marker.Length - 1);
            block[^kept..].CopyTo(buffer);
        }
        return false;
    }

    private delegate bool WindowVisitor(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);

    internal static void RequestSingleClose(IReadOnlyList<(int Pid, nint Handle)> windows, Action<int, nint> close)
    {
        if (windows.Count > 1)
            throw new AgException("检测到多个 Antigravity 窗口，请保存工作并手动退出后重试。");
        if (windows.Count == 1) close(windows[0].Pid, windows[0].Handle);
    }

    private static void CloseWindow(Dictionary<int, Process> matching)
    {
        // Electron can own several project windows in one process. Enumerate
        // every top-level window before asking even the first one to close.
        const uint Owner = 4;
        var windows = new List<(int, nint)>();
        if (!EnumWindows((handle, _) => {
            GetWindowThreadProcessId(handle, out var pid);
            if (matching.ContainsKey(pid) && IsWindowVisible(handle) && GetWindow(handle, Owner) == 0)
                windows.Add((pid, handle));
            return true;
        }, 0)) throw new AgException(CloseFailed);
        RequestSingleClose(windows, (pid, handle) => {
            var process = matching[pid];
            if (process.HasExited) return;
            if (process.MainWindowHandle != handle || !process.CloseMainWindow()) throw new AgException(CloseFailed);
        });
    }

    private static bool Running(string path, bool requestClose = false)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        try {
            using var current = Process.GetCurrentProcess();
            var matching = new Dictionary<int, Process>();
            foreach (var process in processes) {
                try {
                    if (process.HasExited || process.SessionId != current.SessionId ||
                        !DesktopController.MatchesInstallation(process, new(path))) continue;
                    if (!requestClose) return true;
                    matching.Add(process.Id, process);
                } catch (InvalidOperationException) when (process.HasExited) { }
                catch (Win32Exception) when (process.HasExited) { }
            }
            if (matching.Count != 0) CloseWindow(matching);
            return matching.Count != 0;
        } catch (Exception e) when (e is Win32Exception or InvalidOperationException) {
            throw new AgException(CloseFailed);
        } finally { foreach (var process in processes) process.Dispose(); }
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        Running(installation, requestClose: true);
        do {
            await Task.Delay(200, cancellationToken);
            if (!Running(installation)) return;
        } while (timer.Elapsed < TimeSpan.FromSeconds(12));
        throw new AgException(CloseFailed);
    }

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        var start = LaunchInfo(installation, Path.GetDirectoryName(geminiDirectory)!, FileLoginOnly);
        using var desktop = Process.Start(start) ?? throw new IOException();
        var timer = Stopwatch.StartNew();
        do {
            await Task.Delay(300, cancellationToken);
            if (Running(installation)) return;
        } while (timer.Elapsed < TimeSpan.FromSeconds(10));
        throw new IOException();
    }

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);

    public void Publish(byte[] payload)
    {
        // The desktop can migrate to unified storage while it closes. If it
        // did, revert our file and require a fresh capability check next time.
        if (FileLoginOnly != RequiresFileLogin(geminiDirectory, payload.Length))
            throw new AgException("Antigravity 登录方式已发生变化，请重新切换。");
        if (FileLoginOnly) return;
        var pinned = GCHandle.Alloc(payload, GCHandleType.Pinned);
        try {
            var entry = new Credential {
                Type = 1, Target = "gemini:antigravity", User = "antigravity", Persist = 2,
                BlobSize = (uint)payload.Length, Blob = pinned.AddrOfPinnedObject()
            };
            if (!CredWriteW(ref entry, 0)) {
                var code = Marshal.GetLastPInvokeError();
                throw new AgException(code == 8 ? "Windows 凭据管理器空间不足，未能切换账号。"
                    : $"Windows 无法保存 Antigravity 登录信息（错误 {code}）。");
            }
        } finally { pinned.Free(); }
    }
#endif
}
