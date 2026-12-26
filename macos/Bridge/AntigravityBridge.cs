using System.Text.Json;
using CodexAccountSwitcher.Core;

namespace StarSwitcher.Mac;

// Called on Program's event loop. Load the separate store only when its tab is opened.
internal sealed class AntigravityBridge
{
    private readonly Func<string, Guid[], string?, CancellationToken, Task<AgResult>> execute;
    private readonly CancellationTokenSource shutdown = new();
    private readonly HashSet<Task<AgResult>> pending = new();
    private CancellationTokenSource? cancellableOperation;

    internal AntigravityBridge(string data, Action<string> progress)
    {
        var manager = new Lazy<AntigravityManager>(() => {
            var instance = new AntigravityManager(data);
            instance.ProgressChanged += progress;
            return instance;
        });
        execute = (action, ids, text, ct) => manager.Value.ExecuteAsync(action, ids, text, ct);
    }

    internal AntigravityBridge(Func<string, Guid[], string?, CancellationToken, Task<AgResult>> execute)
        => this.execute = execute;

    internal async Task StopAsync()
    {
        var jobs = pending.ToArray();
        shutdown.Cancel();
        try { await Task.WhenAll(jobs); }
        catch { /* Each request reports its own failure in Program. */ }
        shutdown.Dispose();
    }

    internal async Task<AgResult?> ExecuteAsync(JsonElement request)
    {
        var action = request.GetProperty("action").GetString();
        if (action == "cancel") { cancellableOperation?.Cancel(); return null; }
        Guid[] ids = action == "installCli" && !request.TryGetProperty("ids", out _) ? [] :
            request.GetProperty("ids").EnumerateArray().Select(item => item.GetGuid()).Distinct().ToArray();
        var text = request.TryGetProperty("text", out var payload) ? payload.GetString() : null;
        var valid = action switch
        {
            "list" or "syncActive" or "local" => ids.Length == 0,
            "cli" => ids.Length == 0 && text != null,
            "installCli" => ids.Length == 0 && text is null,
            "authorize" => ids.Length <= 1,
            "import" => ids.Length == 0 && !string.IsNullOrWhiteSpace(text),
            // In the shared service an empty selection means every account. The UI always sends explicit IDs.
            "refresh" => ids.Length > 0,
            "switch" or "authorizeSwitch" => ids.Length == 1 && text is null or "keep",
            "edit" => ids.Length > 0 && !string.IsNullOrWhiteSpace(text),
            "delete" or "restore" or "purge" or "export" => ids.Length > 0,
            _ => false
        };
        if (!valid || ids.Contains(Guid.Empty)) throw new InvalidDataException();
        var cancellable = action is "authorize" or "authorizeSwitch" or "import" or "local" or "installCli";
        if (cancellable && cancellableOperation != null) throw new AgException("请等待当前操作完成。");
        using var source = cancellable ? CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token) : null;
        if (source != null) cancellableOperation = source;
        Task<AgResult>? job = null;
        try {
            job = execute(action!, ids, text, source?.Token ?? shutdown.Token);
            pending.Add(job);
            return await job;
        } finally {
            if (job != null) pending.Remove(job);
            if (source != null) cancellableOperation = null;
        }
    }
}
