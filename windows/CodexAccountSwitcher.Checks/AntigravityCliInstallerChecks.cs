using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CodexAccountSwitcher.Core;

internal static class AntigravityCliInstallerChecks
{
    private const string Storage = "https://storage.googleapis.com/antigravity-public/antigravity-cli/";
    private static readonly byte[] Example = "synthetic CLI bytes, never run"u8.ToArray();

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Antigravity CLI 安装检查失败，" + label);
    }

    private sealed class Fixture(byte[] data) : HttpMessageHandler
    {
        internal string? Url, Redirect;
        internal string Version = "1.6.0";
        internal string Hash = Convert.ToHexString(SHA512.HashData(data));
        internal long? Size;
        internal int Requests;
        internal bool Cancel;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests++;
            Check(uri.Scheme == "https" && request.Headers.Authorization == null, "仅匿名 HTTPS");
            if (Cancel) throw new TaskCanceledException();
            if (uri.IdnHost == "antigravity-cli-auto-updater-974169037036.us-central1.run.app") {
                var suffix = uri.AbsolutePath.Contains("darwin") ? "cli_mac_arm64.tar.gz" : "cli_windows_x64.exe";
                var json = JsonSerializer.Serialize(new { version = Version, sha512 = Hash, url = Url ?? Storage + suffix });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            Check(uri.IdnHost == "storage.googleapis.com", "拒绝向其他主机发送请求");
            if (Redirect != null && !uri.AbsolutePath.EndsWith("/trusted.exe", StringComparison.Ordinal)) {
                var result = new HttpResponseMessage(HttpStatusCode.Redirect);
                result.Headers.Location = new Uri(Redirect, UriKind.RelativeOrAbsolute);
                return Task.FromResult(result);
            }
            var content = new ByteArrayContent(data);
            if (Size != null) content.Headers.ContentLength = Size;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static byte[] Archive(params string[] names)
    {
        using var buffer = new MemoryStream();
        using (var compressed = new GZipStream(buffer, CompressionMode.Compress, true))
        using (var archive = new TarWriter(compressed)) {
            foreach (var name in names) {
                if (name == "link") archive.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "agy") { LinkName = "elsewhere" });
                else archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Example) });
            }
        }
        return buffer.ToArray();
    }

    internal static async Task RunAsync()
    {
        var directory = SecureFiles.ResolveStorageRoot(Path.Combine(Path.GetTempPath(), "star-setup-" + Guid.NewGuid().ToString("N")));
        var ct = CancellationToken.None;
        try {
            var win = await AntigravityCliInstaller.InstallAsync(directory, "windows_amd64", new Fixture(Example) { Redirect = "trusted.exe" }, ct);
            Check(win == Path.Combine(directory, "agy.exe") && File.ReadAllBytes(win).SequenceEqual(Example), "Windows 原样下载");
            var tgz = Archive("./release/README", "./release/antigravity");
            var mac = await AntigravityCliInstaller.InstallAsync(directory, "darwin_amd64", new Fixture(tgz), ct);
            Check(mac == Path.Combine(directory, "agy") && File.ReadAllBytes(mac).SequenceEqual(Example), "Mac Intel 提取");
            await AntigravityCliInstaller.InstallAsync(directory, "darwin_arm64", new Fixture(Archive("agy")), ct);
            Check(File.ReadAllBytes(mac).SequenceEqual(Example) && Directory.GetFileSystemEntries(directory).Length == 2,
                "Mac ARM 安装与临时文件清理");
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(mac).HasFlag(UnixFileMode.UserExecute), "用户可执行权限");

            async Task Reject(Fixture fixture, string slug = "windows_amd64")
            {
                try { await AntigravityCliInstaller.InstallAsync(directory, slug, fixture, ct); throw new InvalidOperationException("应拒绝安装"); }
                catch (AgException) { }
                Check(File.ReadAllBytes(win).SequenceEqual(Example) && File.ReadAllBytes(mac).SequenceEqual(Example) &&
                    Directory.GetFileSystemEntries(directory).Length == 2, "失败保留原文件且无残留");
            }

            await Reject(new Fixture("damaged"u8.ToArray()) { Hash = new string('0', 128) });
            await Reject(new Fixture(Example) { Version = "1.5.21" });
            await Reject(new Fixture(Example) { Size = 1024L * 1024 * 1024 + 1 });
            await Reject(new Fixture(Example) { Size = 10 });
            await Reject(new Fixture(Example) { Cancel = true });
            await Reject(new Fixture(Example) { Url = "https://storage.googleapis.com/another-bucket/agy.exe" });
            await Reject(new Fixture(Example) { Url = "https://account@storage.googleapis.com/antigravity-public/antigravity-cli/agy.exe" });
            await Reject(new Fixture(Example) { Url = "https://storage.googleapis.com.example.test/agy.exe" });
            await Reject(new Fixture(Example) { Redirect = "http://storage.googleapis.com/antigravity-public/antigravity-cli/agy.exe" });
            var loop = new Fixture(Example) { Redirect = "again.exe" };
            await Reject(loop);
            Check(loop.Requests <= 7, "限制重定向次数");
            foreach (var content in new[] { Example, Archive("../agy"), Archive("link"), Archive("readme"), Archive("agy", "dir/antigravity") })
                await Reject(new Fixture(content), "darwin_arm64");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var offline = new Fixture(Example);
            try { await AntigravityCliInstaller.InstallAsync(directory, "windows_amd64", offline, cancelled.Token); throw new InvalidOperationException("应取消安装"); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
            Check(offline.Requests == 0, "已取消不下载");
            Console.WriteLine("Antigravity CLI 下载校验、重定向、双架构解压和失败保护离线检查通过。");
        } finally { SecureFiles.DeleteOwnedDirectory(Path.GetDirectoryName(directory)!, directory); }
    }

}
