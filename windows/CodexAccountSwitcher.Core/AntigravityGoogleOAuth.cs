using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Antigravity desktop OAuth interoperability follows Cockpit Tools v1.6.2.
// See docs/antigravity-compatibility.md for source attribution and license.
// This distributed desktop client configuration is not an account credential.
internal sealed class AgGoogleOAuth(string clientId, string clientSecret, Func<Uri, CancellationToken, Task> open)
{
    private const string AuthorizationUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    internal const string NativeUserAgent = "vscode/1.X.X (Antigravity/4.3.0)";
    private const string ConfigurationResource = "StarCodexSwitcher.AntigravityOAuth.json";
    private sealed record ClientConfiguration(string ClientId, string ClientSecret);
    private static readonly Lazy<ClientConfiguration> Configuration = new(ReadConfiguration);
    internal static string DefaultClientId => Configuration.Value.ClientId;
    private const string InvalidConfig = "Google 暂时拒绝了授权客户端，请检查软件更新后重试。";
    private const string Reauthorize = "登录信息与 Antigravity 授权客户端不匹配，请重新授权。";
    internal const string Scope = "openid https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/userinfo.profile https://www.googleapis.com/auth/cclog https://www.googleapis.com/auth/experimentsandconfigs https://www.googleapis.com/auth/aicode";
    internal string ClientId => clientId;

    internal static AgGoogleOAuth Load() => new(DefaultClientId, Configuration.Value.ClientSecret, OpenAsync);

    private static ClientConfiguration ReadConfiguration()
    {
        const string message = "安装包缺少有效的 Google 授权配置，请重新下载最新版安装包。";
        try {
            using var resource = typeof(AgGoogleOAuth).Assembly.GetManifestResourceStream(ConfigurationResource);
            if (resource == null || resource.Length > 16384) throw new AgException(message);
            using var json = JsonDocument.Parse(resource);
            var root = json.RootElement;
            string Read(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? "" : "";
            var id = Read("client_id");
            var secret = Read("client_secret");
            if (!id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) || id.Length > 1024 ||
                secret.Length is 0 or > 8192 || id.Any(c => c <= ' ' || c >= 127) || secret.Any(c => c <= ' ' || c >= 127))
                throw new AgException(message);
            return new ClientConfiguration(id, secret);
        } catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) {
            throw new AgException(message);
        }
    }

    private static Task OpenAsync(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try {
            using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return Task.CompletedTask;
        } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException) {
            throw new AgException("无法打开 Google 授权页，请检查系统默认浏览器。");
        }
    }

    internal async Task<AgCredential> AuthorizeAsync(HttpClient http, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        try {
            using var listener = BrowserAuthorization.Listen(0);
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/oauth-callback";
            var verifier = BrowserAuthorization.Base64Url(RandomNumberGenerator.GetBytes(32));
            var state = BrowserAuthorization.Base64Url(RandomNumberGenerator.GetBytes(32));
            var parameters = new Dictionary<string, string> {
                ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirect,
                ["scope"] = Scope, ["state"] = state, ["access_type"] = "offline",
                ["prompt"] = "consent", ["include_granted_scopes"] = "true", ["code_challenge_method"] = "S256",
                ["code_challenge"] = BrowserAuthorization.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            };
            var query = string.Join('&', parameters.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
            await open(new Uri(AuthorizationUrl + "?" + query), token);
            var code = await BrowserAuthorization.WaitForCodeAsync(listener, state, token, callbackPath: "/oauth-callback");
            listener.Stop();
            return await GrantAsync(http, new() {
                ["grant_type"] = "authorization_code", ["code"] = code,
                ["redirect_uri"] = redirect, ["code_verifier"] = verifier
            }, null, token);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new AgException("浏览器授权超时，请重新授权。");
        } catch (SocketException) {
            throw new AgException("无法接收本机授权回调，请重新授权。");
        } catch (IOException) {
            throw new AgException("Google 授权未完成或已拒绝，请重试。");
        }
    }

    internal Task<AgCredential> RenewAsync(HttpClient http, AgCredential saved, CancellationToken ct)
    {
        if (saved.OAuthClientId != clientId || string.IsNullOrEmpty(saved.RefreshToken))
            throw new AgException(Reauthorize, true);
        return GrantAsync(http, new() {
            ["grant_type"] = "refresh_token", ["refresh_token"] = saved.RefreshToken
        }, saved, ct);
    }

    private async Task<AgCredential> GrantAsync(HttpClient http, Dictionary<string, string> form,
        AgCredential? saved, CancellationToken ct)
    {
        form["client_id"] = clientId;
        form["client_secret"] = clientSecret;
        try {
            for (var attempt = 0; ; ++attempt) {
                using var body = new FormUrlEncodedContent(form);
                using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = body };
                request.Headers.UserAgent.ParseAdd(NativeUserAgent);
                using var response = await http.SendAsync(request, ct);
                var transientStatus = (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;
                using var json = ReadTokenResponse(await response.Content.ReadAsByteArrayAsync(ct), transientStatus);
                var data = json.RootElement;
                string? Text(string name) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
                if (!response.IsSuccessStatusCode) {
                    if (transientStatus && Text("error") is not ("invalid_grant" or "invalid_client" or "unauthorized_client" or "invalid_token" or "access_denied"))
                        throw TemporaryUnavailable();
                    if (saved != null && attempt == 0 && Text("error") == "invalid_grant") {
                        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                        continue;
                    }
                    throw Text("error") switch {
                        "invalid_grant" => new AgException("Google 授权已失效，请重新授权。", saved != null),
                        "invalid_client" or "unauthorized_client" => new AgException(InvalidConfig),
                        "invalid_scope" => new AgException("此 Google 授权配置缺少 Antigravity 所需权限。"),
                        _ => new AgException($"Google 授权失败（HTTP {(int)response.StatusCode}），请重试。")
                    };
                }
                var refresh = Text("refresh_token") ?? saved?.RefreshToken;
                if (Text("access_token") is not { } access || string.IsNullOrEmpty(refresh)
                    || !data.TryGetProperty("expires_in", out var expiry) || expiry.ValueKind != JsonValueKind.Number
                    || !expiry.TryGetInt32(out var seconds) || seconds < 1)
                    throw new AgException("Google 未返回完整的登录信息，请重新授权。");
                return new AgCredential(saved?.Email ?? "", access, refresh, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + seconds,
                    saved?.ProjectId, saved?.Name, Text("id_token") ?? saved?.IdToken, clientId);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) {
            throw new AgException("无法连接 Google 授权服务，请检查网络或代理后重试。") { TransientOAuth = true };
        } catch (JsonException) { throw new AgException("Google 授权服务返回的数据无法识别。"); }
    }

    private static AgException TemporaryUnavailable() =>
        new("Google 授权服务暂时不可用，请稍后重试。") { TransientOAuth = true };

    private static JsonDocument ReadTokenResponse(byte[] data, bool transientStatus)
    {
        try { return JsonDocument.Parse(data); }
        catch (JsonException) when (transientStatus) { throw TemporaryUnavailable(); }
    }
}
