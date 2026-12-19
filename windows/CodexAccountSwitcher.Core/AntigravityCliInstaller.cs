using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public static class AntigravityCliInstaller
{
    private const string ManifestHost = "antigravity-cli-auto-updater-974169037036.us-central1.run.app";
    private const int MaxManifest = 64 * 1024;
    private const long MaxBinary = 1024L * 1024 * 1024;
    private static readonly SemaphoreSlim InstallLock = new(1, 1);

    public static Task<string> InstallAsync(string directory, CancellationToken ct, Action<string>? progress = null)
    {
        var slug = RuntimeInformation.ProcessArchitecture switch {
            Architecture.X64 when OperatingSystem.IsWindows() => "windows_amd64",
            Architecture.X64 when OperatingSystem.IsMacOS() => "darwin_amd64",
            Architecture.Arm64 when OperatingSystem.IsMacOS() => "darwin_arm64",
            _ => throw new AgException("当前系统或处理器不支持自动安装 Antigravity CLI。")
        };
        var handler = WindowsHttp.Handler();
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        return InstallAsync(directory, slug, handler, ct, progress);
    }

    internal static async Task<string> InstallAsync(string directory, string slug, HttpMessageHandler handler, CancellationToken ct,
        Action<string>? progress = null)
    {
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        await InstallLock.WaitAsync(ct);
        try {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // The Windows CLI alone exceeds 300 MB. Allow slow transfers while bounding idle time.
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var token = deadline.Token;
            var mac = slug is "darwin_amd64" or "darwin_arm64";
            if (!mac && slug != "windows_amd64") throw InvalidPackage();
            if (!Path.IsPathFullyQualified(directory)) throw new AgException("请选择本应用的专用安装目录。");
            directory = Path.GetFullPath(directory);
            var target = Path.Combine(directory, mac ? "agy" : "agy.exe");
            SecureFiles.RejectLinks(target);
            if (!Directory.Exists(directory)) SecureFiles.CreatePrivateDirectory(directory);

            using var manifest = new MemoryStream();
            progress?.Invoke("正在检查官方额度查询工具…");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                await DownloadAsync(client, new Uri($"https://{ManifestHost}/manifests/{slug}.json"), manifest, MaxManifest, timeout.Token);
            }
            using var doc = JsonDocument.Parse(manifest.ToArray());
            var root = doc.RootElement;
            string Value(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : throw InvalidPackage();
            var version = Value("version").TrimStart('v').Split('-', '+')[0];
            var hash = Value("sha512");
            if (!Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 || parsed < new Version(1, 5, 22) ||
                hash.Length != 128 || !hash.All(Uri.IsHexDigit) || !Uri.TryCreate(Value("url"), UriKind.Absolute, out var url) ||
                !url.AbsolutePath.EndsWith(mac ? ".tar.gz" : ".exe", StringComparison.OrdinalIgnoreCase)) throw InvalidPackage();

            // Publish only after verification. Neither a shell nor the downloaded executable is started here.
            var payload = Path.Combine(directory, ".agy-" + Guid.NewGuid().ToString("N") + ".tmp");
            var staged = mac ? payload + ".bin" : payload;
            try {
                await using (var file = new FileStream(payload, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true)) {
                    progress?.Invoke("正在下载官方额度查询工具…");
                    await DownloadAsync(client, url, file, MaxBinary, token, progress);
                    progress?.Invoke("正在校验官方额度查询工具…");
                    file.Position = 0;
                    var actual = await SHA512.HashDataAsync(file, token);
                    if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(hash)))
                        throw new AgException("Antigravity CLI 安装包的 SHA-512 校验未通过，请重新下载。");
                    if (mac) {
                        file.Position = 0;
                        await ExtractAsync(file, staged, token);
                    }
                    file.Flush(true);
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                token.ThrowIfCancellationRequested();
                SecureFiles.RejectLinks(target);
                File.Move(staged, target, overwrite: true);
                return target;
            } finally {
                File.Delete(payload);
                if (mac) File.Delete(staged);
            }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new AgException("下载 Antigravity CLI 超时，请检查网络或代理。");
        } catch (HttpRequestException) {
            throw new AgException("无法下载官方 Antigravity CLI，请检查网络或代理。");
        } catch (Exception ex) when (ex is JsonException or InvalidDataException or EndOfStreamException or FormatException or ArgumentException or NotSupportedException) {
            throw InvalidPackage();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new AgException("无法安装 Antigravity CLI，请检查目录权限、可用空间或程序占用情况。");
        } finally { InstallLock.Release(); }
    }

    private static AgException InvalidPackage() => new("官方 Antigravity CLI 安装包格式、大小或版本不符合要求。");

    private static async Task DownloadAsync(HttpClient client, Uri url, Stream output, long limit, CancellationToken ct,
        Action<string>? progress = null)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = idle.Token;
        for (int redirects = 0; redirects <= 5; redirects++) {
            if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
                !(url.IdnHost == ManifestHost || url.IdnHost == "storage.googleapis.com" &&
                    url.AbsolutePath.StartsWith("/antigravity-public/antigravity-cli/", StringComparison.Ordinal)))
                throw new AgException("下载地址不属于官方 Antigravity CLI 服务，已停止安装。");

            idle.CancelAfter(TimeSpan.FromSeconds(60));
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location) {
                url = new Uri(url, location);
                continue;
            }
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new AgException($"官方 Antigravity CLI 下载失败（HTTP {(int)response.StatusCode}），请稍后重试。");
            var expected = response.Content.Headers.ContentLength;
            if (expected == 0 || expected > limit) throw InvalidPackage();
            await using var input = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[65536];
            long total = 0;
            long lastProgress = -1;
            while (true) {
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var count = await input.ReadAsync(buffer, token);
                if (count == 0) break;
                total += count;
                if (total > limit || total > expected) throw InvalidPackage();
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                if (progress != null) {
                    var value = expected is long length ? total * 100 / length : total / (1024 * 1024);
                    if (value == lastProgress) continue;
                    lastProgress = value;
                    progress(expected.HasValue ? $"正在下载官方额度查询工具 · {value}%" : $"正在下载官方额度查询工具 · {value} MB");
                }
            }
            if (total == 0 || expected != null && total != expected) throw InvalidPackage();
            return;
        }
        throw new AgException("官方 Antigravity CLI 下载地址重定向过多，已停止安装。");
    }

    private static async Task ExtractAsync(Stream payload, string staged, CancellationToken ct)
    {
        using var gzip = new GZipStream(payload, CompressionMode.Decompress, leaveOpen: true);
        using var archive = new TarReader(gzip, leaveOpen: true);
        var found = false;
        long remaining = MaxBinary;
        var entries = 0;
        while (await archive.GetNextEntryAsync(copyData: false, cancellationToken: ct) is { } item) {
            var name = item.Name;
            if (++entries > 1024 || name.StartsWith('/') || name.Contains('\\') || name.Contains(':') ||
                name.Split('/').Contains("..") || item.Length > remaining) throw InvalidPackage();
            remaining -= item.Length;
            if (item.EntryType == TarEntryType.Directory) continue;
            if (item.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) throw InvalidPackage();
            if (Path.GetFileName(name) is not ("agy" or "antigravity")) continue;
            if (found || item.Length == 0 || item.DataStream == null) throw InvalidPackage();
            found = true;
            // Never materialize archive paths. Only the one selected regular file is copied.
            await using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            await item.DataStream.CopyToAsync(output, ct);
            if (output.Length != item.Length) throw InvalidPackage();
            output.Flush(true);
        }
        if (!found) throw InvalidPackage();
    }
}
