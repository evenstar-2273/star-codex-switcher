using System.Diagnostics;
using System.Net;

namespace CodexAccountSwitcher.Core;

// Cockpit forwards proxy settings to both Electron and its native language
// server. The latter does not read the Windows Internet Settings used by our
// HTTP client, so inheriting only the launching shell's HTTP_PROXY is not enough.
internal static class AntigravityDesktopProxy
{
    internal static Uri? WindowsSystemProxy()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var handler = WindowsHttp.Handler();
        return handler.Proxy is WebProxy { Address: { } address } ? address : null;
    }

    internal static void Apply(ProcessStartInfo start, Uri? proxy)
    {
        if (proxy == null || !proxy.IsAbsoluteUri || string.IsNullOrWhiteSpace(proxy.Host) ||
            proxy.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5" or "socks5h")) return;
        var address = proxy.GetLeftPart(UriPartial.Authority);
        foreach (var key in new[] { "http_proxy", "https_proxy", "all_proxy", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
            start.Environment[key] = address;

        // Preserve explicit exclusions while always leaving the local Hub and
        // language server reachable. These are per-child settings only.
        var bypass = new[] { "NO_PROXY", "no_proxy" }
            .Select(key => start.Environment.TryGetValue(key, out var value) ? value : null)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => value!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Concat(["localhost", ".localhost", "127.0.0.1", "::1"])
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var noProxy = string.Join(',', bypass);
        start.Environment["no_proxy"] = noProxy;
        start.Environment["NO_PROXY"] = noProxy;

        // Chromium cannot use proxy credentials in this argument. Keep them
        // solely in the child environment, as Cockpit does for credential URLs.
        if (proxy.UserInfo.Length != 0) return;
        start.ArgumentList.Add("--proxy-server=" + address.Replace("socks5h://", "socks5://", StringComparison.Ordinal));
        start.ArgumentList.Add("--proxy-bypass-list=localhost;*.localhost;127.0.0.1;[::1]");
    }
}
