#if os(macOS)
import Foundation
import CryptoKit
import Testing
@testable import SwitcherCore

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
    try MacCredentialStore.write(first, home: home)
    #expect(try MacCredentialStore.read(home) == first)
    try MacCredentialStore.write(second, home: home)
    #expect(try MacCredentialStore.read(home) == second)
    #expect(!FileManager.default.fileExists(atPath: home.appendingPathComponent("auth.json").path))
    try MacCredentialStore.remove(home)
    #expect(try MacCredentialStore.read(home) == nil)
}
#endif
