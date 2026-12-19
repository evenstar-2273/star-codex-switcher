using System.Diagnostics;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed partial class AntigravityNetwork
{
    internal sealed record NativeVersionInfo(string Ide, string GoogleClient);
    private static readonly NativeVersionInfo DefaultNativeVersions = new("2.25.0", "10.3.0");
    private static readonly Lazy<NativeVersionInfo> InstalledNativeVersions = new(() => ReadNativeVersions(NativeAppDirectories()));
    internal static NativeVersionInfo NativeVersions => InstalledNativeVersions.Value;

    // Optional, bounded software metadata reads only. Never launch a process or
    // require a desktop installation to authorize an account or read its quota.
    private static IEnumerable<string> NativeAppDirectories()
    {
        if (OperatingSystem.IsMacOS()) {
            yield return "/Applications/Antigravity.app/Contents/Resources/app";
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (Path.IsPathFullyQualified(home))
                yield return Path.Combine(home, "Applications", "Antigravity.app", "Contents", "Resources", "app");
        } else {
            foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData,
                         Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }) {
                var root = Environment.GetFolderPath(folder);
                if (!Path.IsPathFullyQualified(root)) continue;
                if (folder == Environment.SpecialFolder.LocalApplicationData) root = Path.Combine(root, "Programs");
                yield return Path.Combine(root, "Antigravity", "resources", "app");
            }
        }
    }

    internal static NativeVersionInfo ReadNativeVersions(IEnumerable<string> appDirectories)
    {
        foreach (var app in appDirectories) {
            var ide = ReadMetadataVersion(Path.Combine(app, "product.json"), "ideVersion", "version")
                ?? ReadMetadataVersion(Path.Combine(app, "package.json"), "version")
                ?? ReadDesktopExecutableVersion(app);
            if (ide is null) continue;
            // Cockpit's Cloud Code protocol version has a 2.25.0 floor.
            if (Version.Parse(ide.Split('-', '+')[0]) < new Version(2, 25, 0)) ide = DefaultNativeVersions.Ide;
            var google = ReadMetadataVersion(Path.Combine(app, "node_modules", "google-auth-library", "package.json"), "version");
            return new NativeVersionInfo(ide, google ?? DefaultNativeVersions.GoogleClient);
        }
        return DefaultNativeVersions;
    }

    private static string? ReadDesktopExecutableVersion(string appDirectory)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var executable = Path.GetFullPath(Path.Combine(appDirectory, "..", "..", "Antigravity.exe"));
        try {
            if (!File.Exists(executable)) return null;
            return NormalizeDesktopVersion(FileVersionInfo.GetVersionInfo(executable).ProductVersion);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException) {
            return null;
        }
    }

    internal static string? NormalizeDesktopVersion(string? version) =>
        version is { Length: > 0 and <= 64 } && Version.TryParse(version.Trim(), out var parsed) && parsed.Build >= 0
            ? parsed.ToString(3) : null;

    private static string? ReadMetadataVersion(string path, params string[] fields)
    {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 1024 * 1024) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in fields) {
                if (!document.RootElement.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String) continue;
                var version = value.GetString()?.Trim();
                if (version is null || version.Length is 0 or > 64 ||
                    version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '+')) continue;
                var numeric = version.Split('-', '+')[0];
                if (numeric.Split('.').Length == 3 && Version.TryParse(numeric, out _)) return version;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException) { }
        return null;
    }
}
