using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountSwitcher.Core;

public sealed record DesktopInstallation(string Executable, string? AppUserModelId = null);

public interface IDesktopOperations
{
    Task CloseAsync(CancellationToken cancellationToken);
    Task OpenAsync(CancellationToken cancellationToken);
}

public sealed class DesktopController(Func<CancellationToken, Task<DesktopInstallation>> discover) : ICodexDesktop
{
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorSuccess = 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder? appUserModelId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint length, StringBuilder? family);

    public static async Task<DesktopInstallation> DiscoverAsync(string? explicitPath, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full) || !Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("The configured Codex Desktop executable was not found.");
            return new(full);
        }
        // The Store package executable may be named ChatGPT.exe. Discover from the manifest;
        // process-name matching alone can close unrelated apps or a codex.exe CLI.
        const string script = "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); $p = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1; if ($p) { [xml]$m = Get-Content -LiteralPath (Join-Path $p.InstallLocation 'AppxManifest.xml'); $a = @($m.Package.Applications.Application)[0]; @{ executable = (Join-Path $p.InstallLocation $a.Executable); appId = ($p.PackageFamilyName + '!' + $a.Id) } | ConvertTo-Json -Compress }";
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command"); info.ArgumentList.Add(script);
        using var process = Process.Start(info) ?? throw new IOException("Could not inspect the Codex Desktop installation.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        var json = await output; await errors;
        if (process.ExitCode != 0) throw new IOException("Could not inspect the Codex Desktop installation.");
        if (!string.IsNullOrWhiteSpace(json))
        {
            using var document = JsonDocument.Parse(json);
            var path = document.RootElement.GetProperty("executable").GetString();
            if (path != null && File.Exists(path)) return new(path, document.RootElement.GetProperty("appId").GetString());
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var relative in new[] { @"Programs\Codex\Codex.exe", @"OpenAI\Codex\Codex.exe" })
        {
            var path = Path.Combine(local, relative);
            if (File.Exists(path)) return new(path);
        }
        throw new FileNotFoundException("Codex Desktop was not found. Install Codex Desktop before switching.");
    }

    private static List<Process> FindDesktopProcesses(DesktopInstallation installation)
    {
        var result = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(installation.Executable)))
        {
            try
            {
                if (!process.HasExited && MatchesInstallation(process, installation))
                { result.Add(process); continue; }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Recheck a racing exit instead of treating a vanished process as a blocker.
                try { if (process.HasExited) { process.Dispose(); continue; } } catch (InvalidOperationException) { process.Dispose(); continue; }
                process.Dispose();
                foreach (var match in result) match.Dispose();
                throw new IOException("Could not inspect a matching Desktop process. Close Codex Desktop manually before switching.");
            }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
        return result;
    }

    internal static bool MatchesInstallation(Process process, DesktopInstallation installation)
    {
        // Limited-query handles work even when MainModule/VM_READ is unavailable.
        // AUMID and package family distinguish Store ChatGPT from the Codex executable of the same name.
        using var handle = OpenProcess(0x1000, false, process.Id);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (installation.AppUserModelId is { } expectedAppUserModelId &&
            ReadApplicationUserModelId(handle.DangerousGetHandle()) is { } actualAppUserModelId)
            return string.Equals(actualAppUserModelId, expectedAppUserModelId, StringComparison.OrdinalIgnoreCase);
        uint familyLength = 0;
        if (installation.AppUserModelId is { } expected && GetPackageFamilyName(handle, ref familyLength, null) == ErrorInsufficientBuffer) {
            var family = new StringBuilder((int)familyLength);
            if (GetPackageFamilyName(handle, ref familyLength, family) == ErrorSuccess && expected.Contains('!') && family.ToString().Contains('_'))
                return !IsOtherPackage(expected, family.ToString());
        }
        uint length = 32768; var path = new StringBuilder((int)length);
        if (!QueryFullProcessImageName(handle, 0, path, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return string.Equals(path.ToString(), installation.Executable, StringComparison.OrdinalIgnoreCase);
    }
    internal static bool IsOtherPackage(string expectedAppId, string observedFamily) =>
        expectedAppId.Contains('!') && observedFamily.Contains('_') &&
        !string.Equals(expectedAppId.Split('!')[0], observedFamily, StringComparison.OrdinalIgnoreCase);

    private static string? ReadApplicationUserModelId(IntPtr handle)
    {
        uint length = 0;
        var result = GetApplicationUserModelId(handle, ref length, null);
        if (result != ErrorInsufficientBuffer || length == 0) return null;

        var value = new StringBuilder((int)length);
        result = GetApplicationUserModelId(handle, ref length, value);
        return result == ErrorSuccess ? value.ToString() : null;
    }

    public Task CloseAsync(CancellationToken cancellationToken) => CloseAsync(cancellationToken, TimeSpan.FromSeconds(30));

    internal async Task CloseAsync(CancellationToken cancellationToken, TimeSpan exitTimeout)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Store package paths are versioned, so resolve the executable for every handoff.
        var installation = await discover(cancellationToken);
        var processes = FindDesktopProcesses(installation);
        try
        {
            if (processes.Count == 0) {
                // A second complete snapshot also covers startup/exit races before profile writes.
                await Task.Delay(100, cancellationToken);
                processes.AddRange(FindDesktopProcesses(installation));
                if (processes.Count == 0) return;
            }
            // Keep handles to descendants as well: Kill(true) and waiting for the root alone
            // do not guarantee its app-server children have exited before auth.json changes.
            var rootCount = processes.Count;
            DesktopProcessTree.IncludeDescendants(processes);
            var stopwatch = Stopwatch.StartNew();
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var process in processes.Take(rootCount))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            }
            // The captured handles pin identity even after the UI parent exits.
            // Avoid recursive Chromium tree termination; wait briefly for natural backend exit.
            if (processes.Skip(rootCount).Any(process => !process.HasExited))
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(500, exitTimeout.TotalMilliseconds)), cancellationToken);
            foreach (var process in processes.Skip(rootCount)) {
                cancellationToken.ThrowIfCancellationRequested();
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = FindDesktopProcesses(installation);
                var count = remaining.Count;
                foreach (var process in remaining) process.Dispose();
                if (count == 0 && processes.All(process => process.HasExited)) {
                    await Task.Delay(100, cancellationToken);
                    var verified = FindDesktopProcesses(installation);
                    var stopped = verified.Count == 0;
                    foreach (var process in verified) process.Dispose();
                    if (stopped) return;
                }
                if (stopwatch.Elapsed > exitTimeout)
                    throw new TimeoutException($"Codex Desktop or its child processes did not exit within {exitTimeout.TotalSeconds:g} seconds. Close them manually before switching; the account was not changed.");
                await Task.Delay(200, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or AggregateException)
        {
            throw new IOException("Could not terminate Codex Desktop and its child processes. Close them manually before switching; the account was not changed.", ex);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private DesktopInstallation? observedInstallation;
    async Task<DesktopStatus> ICodexDesktop.InspectAsync(int port, CancellationToken ct)
    {
        // Cache only the successful live probe. Close and launch still resolve
        // the Store manifest again, including after a package update.
        var installation = observedInstallation ??= await discover(ct);
        var processes = FindDesktopProcesses(installation);
        try {
            if (processes.Count == 0) {
                observedInstallation = null;
                if (installation.AppUserModelId != null && !File.Exists(installation.Executable)) return DesktopStatus.Unavailable;
                return DesktopStatus.Stopped;
            }
            if (port < 1024 || !OperatingSystem.IsWindows()) return DesktopStatus.Unavailable;
            var pid = LoopbackListener(port);
            using var current = Process.GetCurrentProcess();
            return processes.Any(p => p.Id == pid && !p.HasExited && p.SessionId == current.SessionId)
                ? DesktopStatus.Connected : DesktopStatus.Unavailable;
        } finally { foreach (var process in processes) process.Dispose(); }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, int reserved);
    private static int LoopbackListener(int port)
    {
        const int ipv4 = 2, ownerPidListener = 3;
        int size = 0;
        if (GetExtendedTcpTable(IntPtr.Zero, ref size, false, ipv4, ownerPidListener, 0) != ErrorInsufficientBuffer ||
            size < 4 || size > 16 * 1024 * 1024) return -1;
        var table = Marshal.AllocHGlobal(size);
        try {
            if (GetExtendedTcpTable(table, ref size, false, ipv4, ownerPidListener, 0) != 0) return -1;
            // MIB_TCPTABLE_OWNER_PID: count followed by six DWORDs per listener.
            var count = Marshal.ReadInt32(table);
            if (count < 0 || count > (size - 4) / 24) return -1;
            for (var i = 0; i < count; i++) {
                var row = table + 4 + i * 24;
                if (Marshal.ReadInt32(row, 4) == 0x0100007f &&
                    (Marshal.ReadByte(row, 8) << 8 | Marshal.ReadByte(row, 9)) == port) return Marshal.ReadInt32(row, 20);
            }
            return -1;
        } finally { Marshal.FreeHGlobal(table); }
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint pid);
    }

    public Task OpenAsync(CancellationToken cancellationToken) => OpenAsync(0, cancellationToken);
    public async Task OpenAsync(int port, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        observedInstallation = null;
        var installation = await discover(cancellationToken);
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        const string address = "--remote-debugging-address=127.0.0.1";
        var option = $"--remote-debugging-port={port}";
        if (port > 0 && installation.AppUserModelId != null && OperatingSystem.IsWindows()) {
            // Explorer shell:AppsFolder activation silently discards arguments.
            var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
            var manager = (IApplicationActivationManager)Activator.CreateInstance(type)!;
            try { manager.ActivateApplication(installation.AppUserModelId, address + " " + option, 0, out _); }
            finally { Marshal.ReleaseComObject(manager); }
        } else {
            var info = installation.AppUserModelId == null
                ? new ProcessStartInfo(installation.Executable) { UseShellExecute = true }
                : new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                    { UseShellExecute = false, CreateNoWindow = true };
            if (installation.AppUserModelId != null) info.ArgumentList.Add("shell:AppsFolder\\" + installation.AppUserModelId);
            if (port > 0) { info.ArgumentList.Add(address); info.ArgumentList.Add(option); }
            using var launched = Process.Start(info) ?? throw new IOException("Codex Desktop could not be opened; the selected account remains active.");
        }
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var running = FindDesktopProcesses(installation);
            var count = running.Count;
            foreach (var process in running) process.Dispose();
            if (count > 0) return;
            await Task.Delay(250, cancellationToken);
        }
        throw new IOException("Codex Desktop did not start within 15 seconds. Open it manually; the selected account remains active.");
    }
}
