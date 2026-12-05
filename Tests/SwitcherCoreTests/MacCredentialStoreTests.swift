#if os(macOS)
import Foundation
import CryptoKit
import Testing
@testable import SwitcherCore

@Test func macPhysicalStoragePathsAcceptSystemAliasesButRejectInternalLinks() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent("star-physical-path-" + UUID().uuidString)
    defer { try? FileManager.default.removeItem(at: root) }
    let base = root.appendingPathComponent("accounts")
    let store = AccountStore(baseURL: base, activeHomeURL: root.appendingPathComponent("codex"))
    #expect(try await store.loadRegistry().accounts.isEmpty)
    let physical = MacStoragePaths.root(base)
    #expect(physical.path.hasPrefix("/private/var/") || !root.path.hasPrefix("/var/"))
    let outside = root.appendingPathComponent("outside.json")
    let bytes = Data("PRESERVE".utf8)
    try bytes.write(to: outside)
    try FileManager.default.createSymbolicLink(at: physical.appendingPathComponent("settings.json"), withDestinationURL: outside)
    await #expect(throws: (any Error).self) { try await store.loadSettings() }
    #expect(try Data(contentsOf: outside) == bytes)
}

@Test func macStorageSelectionMatchesOfficialConfig() throws {
    #expect(try MacCredentialStore.parseMode("") == .file)
    #expect(try MacCredentialStore.parseMode("cli_auth_credentials_store = 'keyring' # comment") == .keyring)
    #expect(try MacCredentialStore.parseMode("cli_auth_credentials_store = \"auto\"") == .auto)
    #expect(try MacCredentialStore.parseMode("[profiles.work]\ncli_auth_credentials_store='keyring'") == .file)
    #expect(throws: MacCredentialStore.Failure.self) { try MacCredentialStore.parseMode("cli_auth_credentials_store = invalid") }
    let home = URL(fileURLWithPath: "/private/tmp/star-keychain-fixture")
    let expected = "cli|" + String(SHA256.hash(data: Data(home.path.utf8)).map { String(format: "%02x", $0) }.joined().prefix(16))
    #expect(MacCredentialStore.accountKey(home) == expected)
}

// Uses a unique temporary home -> unique Codex Keychain account. Never reads an
// existing user's item. Only enable on a disposable CI runner or a test Mac.
@Test func isolatedMacKeychainRoundTrip() throws {
    guard ProcessInfo.processInfo.environment["STAR_MAC_KEYCHAIN_TEST"] == "1" else { return }
    let home = FileManager.default.temporaryDirectory.appendingPathComponent("star-keychain-check-" + UUID().uuidString).resolvingSymlinksInPath()
    try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    defer { try? MacCredentialStore.remove(home); try? FileManager.default.removeItem(at: home) }
    try Data("cli_auth_credentials_store = 'keyring'\n".utf8).write(to: home.appendingPathComponent("config.toml"))
    #expect(try MacCredentialStore.read(home) == nil)
    let first = Data(#"{"tokens":{"access_token":"synthetic-first"}}"#.utf8)
    let second = Data(#"{"tokens":{"access_token":"synthetic-second"}}"#.utf8)
    let fallback = home.appendingPathComponent("auth.json")
    try second.write(to: fallback)
    try MacCredentialStore.write(first, home: home)
    #expect(try MacCredentialStore.read(home) == first)
    #expect(!FileManager.default.fileExists(atPath: fallback.path))
    try MacCredentialStore.write(second, home: home)
    #expect(try MacCredentialStore.read(home) == second)
    #expect(!FileManager.default.fileExists(atPath: home.appendingPathComponent("auth.json").path))
    try MacCredentialStore.remove(home)
    #expect(try MacCredentialStore.read(home) == nil)
    try Data("cli_auth_credentials_store = 'auto'\n".utf8).write(to: home.appendingPathComponent("config.toml"))
    try second.write(to: fallback)
    #expect(try MacCredentialStore.read(home) == second)
    try MacCredentialStore.write(first, home: home)
    #expect(try MacCredentialStore.read(home) == first)
    #expect(!FileManager.default.fileExists(atPath: fallback.path))
    try MacCredentialStore.remove(home)
    #expect(try MacCredentialStore.read(home) == nil)

    // A malformed fallback path must never cause recursive deletion.
    try FileManager.default.createDirectory(at: fallback, withIntermediateDirectories: false)
    let preserved = fallback.appendingPathComponent("preserve.txt")
    try Data("PRESERVE".utf8).write(to: preserved)
    #expect(throws: MacCredentialStore.Failure.self) { try MacCredentialStore.write(first, home: home) }
    #expect(try Data(contentsOf: preserved) == Data("PRESERVE".utf8))
}
#endif
