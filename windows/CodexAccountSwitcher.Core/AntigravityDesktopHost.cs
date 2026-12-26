using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexAccountSwitcher.Core;

// Only operate on the standalone desktop application. In particular, never
// close an IDE, a CLI, or an unrelated Electron process by name alone.
internal sealed class AntigravityDesktopHost : IAgDesktopHost
{
    private string installation = "";
    public Task<Func<Task<bool>>?> CaptureReloadAsync(CancellationToken ct) => AntigravityServiceReload.Capture(installation, ct);
    private const string NotFound = "找不到 Antigravity 桌面版，请先安装 2.0 或更高版本。";
    private const string CloseFailed = "Antigravity 未正常退出，请保存工作并手动退出后重试。";
    private const string FileStorage = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";

    internal static ProcessStartInfo LaunchInfo(string path, string home, bool fileLoginOnly, Uri? proxy = null)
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
#if !MACOS
        AntigravityDesktopProxy.Apply(start, proxy);
#endif
        return start;
    }

#if MACOS
    public bool FileLoginOnly => false;
    public byte[]? ReadLocal(string directory) => AntigravityDesktopKeychain.Read();
    public byte[]? ObserveActive(string directory) => AntigravityDesktopKeychain.Read(silent:true);

    public void Prepare(string directory, byte[] payload, string email)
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
    private string loginEmail = "";
    private bool unifiedLogin;
    public bool FileLoginOnly => false;
    public byte[]? ReadLocal(string directory) => AntigravityWindowsCredential.ReadDesktop(directory);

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

    public void Prepare(string directory, byte[] payload, string email)
    {
        var installed = Candidates().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (installed.Length == 0) throw new AgException(NotFound);
        var running = installed.Where(path => Running(path)).ToArray();
        if (running.Length > 1) throw new AgException("有多个 Antigravity 桌面版正在运行，请先退出后重试。");
        installation = running.FirstOrDefault() ?? installed[0];
        if (FileVersionInfo.GetVersionInfo(installation).ProductMajorPart == 1) throw new AgException(NotFound);
        geminiDirectory = directory;
        loginEmail = email;
        unifiedLogin = AntigravityWindowsCredential.Preflight(directory, payload, email);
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
        var start = LaunchInfo(installation, Path.GetDirectoryName(geminiDirectory)!, FileLoginOnly,
            AntigravityDesktopProxy.WindowsSystemProxy());
        using var desktop = Process.Start(start) ?? throw new IOException();
        var timer = Stopwatch.StartNew();
        do {
            await Task.Delay(300, cancellationToken);
            if (Running(installation)) return;
        } while (timer.Elapsed < TimeSpan.FromSeconds(10));
        throw new IOException();
    }

    public void Publish(byte[] payload) =>
        AntigravityWindowsCredential.Publish(geminiDirectory, payload, loginEmail, unifiedLogin);
#endif
}
