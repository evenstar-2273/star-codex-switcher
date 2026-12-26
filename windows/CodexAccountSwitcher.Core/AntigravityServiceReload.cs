using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexAccountSwitcher.Core;

// Shared login can be picked up by the desktop supervisor without replacing its windows.
// Probe before and after publishing. Never signal the window, a CLI or a sibling instance.
internal static class AntigravityServiceReload
{
    internal sealed record Identity(int Pid, long Started, string Exe);
    internal sealed record Node(Identity Id, int Parent, string[] Args);
    internal sealed record Snapshot(Identity Root, Identity[] Services);
    private static readonly StringComparison MatchPath = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static string Name(Identity id) => Path.GetFileNameWithoutExtension(id.Exe).ToLowerInvariant();
    private static bool Helper(Node node) => node.Args.Any(a => a.StartsWith("--type=", StringComparison.Ordinal));
    private static bool Service(Node node)
    {
        var args = node.Args;
        bool Option(string key, string value)
        {
            var options = args.Select((arg,i) => arg == key ? args.ElementAtOrDefault(i+1) ?? "" :
                arg.StartsWith(key + "=",StringComparison.Ordinal) ? arg[(key.Length+1)..] : null).OfType<string>().ToArray();
            return options.Length == 1 && options[0] == value;
        }
        return Name(node.Id) == "language_server" && args.Contains("--standalone") &&
            Option("--app_data_dir","antigravity") && Option("--subclient_type","hub") &&
            !args.Any(a => a.Split('=')[0] is "--headless" or "--persistent_mode");
    }
    internal static Snapshot? Select(Node[] rows, string[] paths)
    {
        bool Main(Node row) => paths.Any(path => string.Equals(row.Id.Exe, path, MatchPath));
        var roots = rows.Where(r => Main(r) && !Helper(r)).ToArray();
        if (roots.Length == 0 && !rows.Any(Main)) return null;
        if (roots.Length != 1) throw new AgException("无法唯一确认 Antigravity 主窗口，已停止切换，请关闭其他实例后重试。");
        var root = roots[0].Id;
        var byId = rows.ToDictionary(p => p.Id.Pid);
        bool Owned(Node child)
        {
            for (var depth = 0; depth < 12; depth++) {
                if (!byId.TryGetValue(child.Parent, out var parent) || parent.Id.Started > child.Id.Started) break;
                if (parent.Id == root) return true;
                if (!Main(parent) || !Helper(parent)) break;
                child = parent;
            }
            return false;
        }
        return new(root, rows.Where(r => Service(r) && Owned(r)).Select(r => r.Id).OrderBy(p => p.Pid).ToArray());
    }

    internal static bool Replaced(Snapshot before, Snapshot? after) =>
        before.Services.Length > 0 && after?.Root == before.Root && after.Services.Length >= before.Services.Length &&
        !after.Services.Intersect(before.Services).Any() && before.Services.All(old => after.Services.Any(now => now.Exe == old.Exe));

    internal static async Task<Func<Task<bool>>?> Capture(string installation, CancellationToken ct)
    {
        try {
            var before = await Read(installation, ct);
            if (before == null) return null;
            return async () => {
                if (before.Services.Length == 0) return false;
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var current = await Read(installation, limit.Token);
                if (before.Root != current?.Root || !before.Services.SequenceEqual(current.Services)) return false;
                foreach (var child in current.Services) {
                    using var process = Process.GetProcessById(child.Pid);
                    if (Identify(process) != child || process.HasExited) return false;
                    process.Kill(entireProcessTree:false);
                }
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(8)) {
                    await Task.Delay(400,limit.Token);
                    var after = await Read(installation, limit.Token);
                    if (after?.Root != before.Root) return false;
                    if (Replaced(before,after)) return true;
                }
                return false;
            };
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AgException) { throw; }
        catch { throw new AgException("无法核实 Antigravity 进程，已保留窗口和原登录。可改用重启切换。"); }
    }

    private static Identity Identify(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks,
        process.MainModule?.FileName ?? throw new InvalidDataException());

    private static async Task<string> Output(string program, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute=false, RedirectStandardOutput=true,
            RedirectStandardError=true, CreateNoWindow=true, StandardOutputEncoding=System.Text.Encoding.UTF8 };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var tool = Process.Start(start) ?? throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try {
            var output = tool.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = tool.StandardError.ReadToEndAsync(timeout.Token);
            await tool.WaitForExitAsync(timeout.Token);
            await errors;
            if (tool.ExitCode != 0) throw new InvalidDataException();
            return await output;
        } catch { try { if (!tool.HasExited) tool.Kill(); } catch {} throw; }
    }

    private static async Task<Snapshot?> Read(string installation, CancellationToken ct)
    {
        var rows = new List<Node>();
        void Add(int pid, int parent, string command)
        {
            using var process = Process.GetProcessById(pid);
            if (string.IsNullOrWhiteSpace(command)) throw new InvalidDataException();
            var args = Regex.Matches(command, "\"[^\"]*\"|[^\\s\"]+").Select(m => m.Value.Trim('"')).ToArray();
            rows.Add(new(Identify(process),parent,args));
        }
#if MACOS
        var paths = new[] { "Antigravity", "Electron" }.Select(n => Path.Combine(installation,"Contents/MacOS",n)).ToArray();
        var listing = await Output("/bin/ps",ct,"-xww","-o","pid=,ppid=,comm=");
        var ids = new Dictionary<int,int>();
        foreach (var line in listing.Split('\n')) {
            var fields = line.Trim().Split(' ',3,StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 3 && Path.GetFileName(fields[2]) is "Antigravity" or "Electron" or "language_server")
                ids.Add(int.Parse(fields[0]),int.Parse(fields[1]));
        }
        if (ids.Count != 0) {
            var commands = await Output("/bin/ps",ct,"-ww","-p",string.Join(",",ids.Keys),"-o","pid=,command=");
            foreach (var line in commands.Split('\n',StringSplitOptions.RemoveEmptyEntries)) {
                var fields = line.Trim().Split(' ',2,StringSplitOptions.RemoveEmptyEntries);
                var pid = int.Parse(fields[0]);
                Add(pid, ids[pid], fields[1]);
            }
        }
#else
        string[] paths = [installation];
        var script = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $session = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
            $items = @(Get-CimInstance Win32_Process -Filter "SessionId=$session AND (Name='Antigravity.exe' OR Name='Electron.exe' OR Name='language_server.exe')" | Select-Object ProcessId,ParentProcessId,CommandLine)
            ConvertTo-Json -InputObject $items -Compress
            """;
        var shell = Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
        using var json = JsonDocument.Parse(await Output(shell,ct,"-NoProfile","-NonInteractive","-Command",script));
        foreach (var row in json.RootElement.EnumerateArray())
            Add(row.GetProperty("ProcessId").GetInt32(),row.GetProperty("ParentProcessId").GetInt32(),row.GetProperty("CommandLine").GetString() ?? "");
#endif
        return Select(rows.ToArray(),paths);
    }
}
