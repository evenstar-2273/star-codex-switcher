using System.Diagnostics;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Desktop can be launched independently of the switcher. Inspect local turn
// boundaries only, without enabling a debugging port or sending chat content.
internal sealed class SwitchTaskGuard
{
    internal enum Activity { Idle, Busy, Unknown }
    private TaskCompletionSource<string>? choice;
    private readonly HashSet<string> unfinished = new(StringComparer.Ordinal);
    private readonly string root;
    private readonly TimeSpan interval;
    internal SwitchTaskGuard(string home, TimeSpan? interval = null)
    {
        root = Path.Combine(home, "sessions");
        this.interval = interval ?? TimeSpan.FromSeconds(2);
    }

    internal void Decide(string decision) => Volatile.Read(ref choice)?.TrySetResult(decision);

    internal Activity Inspect(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        try {
            SecureFiles.RejectLinks(root);
            var cutoff = DateTime.UtcNow.AddDays(-1);
            var scan = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false, MaxRecursionDepth = 6 };
            var unknown = false;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.jsonl", scan)) {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > TimeSpan.FromSeconds(4)) return Activity.Unknown;
                if (file.LastWriteTimeUtc < cutoff && !unfinished.Contains(file.FullName)) continue;
                var activity = ReadTail(file.FullName);
                if (activity == Activity.Busy) unfinished.Add(file.FullName);
                else if (activity == Activity.Idle) unfinished.Remove(file.FullName);
                else unknown = true;
            }
            if (unfinished.Count > 0) return Activity.Busy;
            return unknown ? Activity.Unknown : Activity.Idle;
        } catch (DirectoryNotFoundException) when (unfinished.Count == 0 && !Directory.Exists(root)) { return Activity.Idle; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return Activity.Unknown; }
    }

    private static Activity ReadTail(string path)
    {
        SecureFiles.RejectLinks(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        if (length == 0) return Activity.Unknown;
        // Read newest frames first. A truncated start, huge frame or unfinished
        // write cannot establish idleness. Do not deserialize tool payloads.
        var size = (int)Math.Min(length, 4 * 1024 * 1024);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try {
            var end = size;
            for (var offset = size; offset > 0;) {
                var start = Math.Max(0, offset - 65536);
                file.Position = length - size + start;
                file.ReadExactly(buffer.AsSpan(start, offset - start));
                for (var i = offset - 1; i >= start; i--) {
                    if (buffer[i] != '\n' && (i != 0 || size != length)) continue;
                    var first = buffer[i] == '\n' ? i + 1 : i;
                    var line = buffer.AsMemory(first, end - first);
                    end = i;
                    if (line.Length == 0) continue;
                    if (line.Span.TrimEnd((byte)'\r').IsEmpty) continue;
                    if (first + line.Length == size && buffer[size - 1] != '\n') return Activity.Unknown;
                    if (line.Span.IndexOf("\"event_msg\""u8) < 0) continue;
                    using var doc = JsonDocument.Parse(line);
                    var row = doc.RootElement;
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("type", out var kind) || !kind.ValueEquals("event_msg") ||
                        !row.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object ||
                        !payload.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) continue;
                    switch (type.GetString()) {
                        case "task_started": case "turn_started": return Activity.Busy;
                        case "task_complete": case "turn_complete": case "turn_aborted":
                        case "turn_failed": case "task_failed": case "task_aborted": return Activity.Idle;
                    }
                }
                offset = start;
            }
            return Activity.Unknown;
        } finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal async Task<string> ConfirmAsync(Action<SwitchProgress>? report, bool restart, CancellationToken ct)
    {
        var state = await Task.Run(() => Inspect(ct), ct);
        if (state == Activity.Idle) return "idle";
        if (report == null) throw new IOException("无法确认 Codex 任务已完成，已停止操作。");
        var waiting = false;
        var previousIdle = false;
        var action = restart ? "重启" : "切换";
        try {
            while (true) {
                var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref choice, reply);
                var message = state == Activity.Unknown ? "暂时无法确认 Codex 是否空闲。" : "检测到 Codex 可能还有未完成的任务。";
                report(new(8, waiting ? "正在等待 Codex 空闲…" : message, Activity: waiting ? "waiting" : "prompt"));
                if (waiting) {
                    while (!reply.Task.IsCompleted) {
                        var delay = Task.Delay(interval, ct);
                        if (await Task.WhenAny(reply.Task, delay) == reply.Task) break;
                        ct.ThrowIfCancellationRequested();
                        state = await Task.Run(() => Inspect(ct), ct);
                        if (state == Activity.Idle && previousIdle) { reply.TrySetResult("idle"); break; }
                        previousIdle = state == Activity.Idle;
                    }
                }
                var result = await reply.Task.WaitAsync(ct);
                if (result == "switchWait") { waiting = true; continue; }
                if (result == "switchCancel") report(new(0, "已取消" + action + "，Codex 仍保持当前状态。", Activity: "cancelled"));
                return result;
            }
        } finally { Volatile.Write(ref choice, null); }
    }

    internal async Task CheckAgainAsync(CancellationToken ct)
    {
        if (await Task.Run(() => Inspect(ct), ct) != Activity.Idle)
            throw new IOException("验证期间检测到新任务或无法确认 Codex 空闲，已保留当前登录。请重新确认后切换。");
    }
}
