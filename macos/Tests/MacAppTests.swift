import Foundation
import Testing
@testable import StarCodexSwitcher

@MainActor @Test func desktopSelectionRequiresAnExecutableAppNotCLI() throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent("star-desktop-entry-" + UUID().uuidString)
    defer { try? FileManager.default.removeItem(at: root) }
    let app = root.appendingPathComponent("中文 Codex.app")
    let executable = app.appendingPathComponent("Contents/MacOS/Codex")
    try FileManager.default.createDirectory(at: executable.deletingLastPathComponent(), withIntermediateDirectories: true)
    let metadata = ["CFBundleIdentifier": "com.openai.codex", "CFBundleExecutable": "Codex", "CFBundlePackageType": "APPL"]
    try PropertyListSerialization.data(fromPropertyList: metadata, format: .xml, options: 0).write(to: app.appendingPathComponent("Contents/Info.plist"))
    try Data("fixture, never executed".utf8).write(to: executable)
    try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: executable.path)
    #expect(!MacDesktop.valid(app))
    try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: executable.path)
    #expect(MacDesktop.valid(app))
    #expect(!MacDesktop.valid(executable))
    #expect(!MacDesktop.valid(root.appendingPathComponent("missing.app")))
}

@Test func onlyDirectBundledAppServersAreEligibleForShutdown() {
    let bundle = "/Applications/中文 Codex.app"
    for executable in MacProcessIdentity.bundledExecutables(bundle) {
        func matches(_ args: [String], executable override: String? = nil) -> Bool {
            MacProcessIdentity.isDirectAppServer(.init(executable: override ?? executable, arguments: [executable] + args, home: nil), bundle: bundle)
        }
        #expect(matches(["app-server"]))
        #expect(matches(["-c", "instructions=keep app-server as text", "--enable=test", "app-server", "--analytics-default-enabled"]))
        #expect(!matches(["exec", "app-server"]))
        #expect(!matches(["app-server", "daemon"]))
        #expect(!matches(["-c", "app-server"]))
        #expect(!matches(["--config=", "app-server"]))
        #expect(!matches(["--unknown", "app-server"]))
        #expect(!matches(["app-server"], executable: executable + "-other"))
    }
}

@Test func processHomePreservesSpacesAndIgnoresArguments() throws {
    // KERN_PROCARGS2: argc, executable, padding, argv, environment.
    let strings = "/Applications/Codex.app/Contents/MacOS/Codex\0\0Codex\0CODEX_HOME=/wrong-argument\0HOME=/Users/fixture\0CODEX_HOME=/Users/fixture/中文 空格/.codex\0\0"
    let bytes: [UInt8] = [2, 0, 0, 0] + Array(strings.utf8)
    #expect(try MacProcessIdentity.decode(bytes) == "/Users/fixture/中文 空格/.codex")
    #expect(throws: MacFailure.self) { try MacProcessIdentity.decode([1, 0, 0, 0]) }
    #expect(throws: MacFailure.self) { try MacProcessIdentity.resolvedHome("relative/path") }
}

@Test func noHomeEnvironmentUsesDefaultOnlyAfterValidParse() throws {
    let bytes: [UInt8] = [1, 0, 0, 0] + Array("/Applications/Codex.app/Contents/MacOS/Codex\0Codex\0HOME=/Users/fixture\0\0".utf8)
    #expect(try MacProcessIdentity.decode(bytes) == nil)
    #expect(try MacProcessIdentity.resolvedHome(nil).hasSuffix("/.codex"))
}

@Test func nativeDisplayAcceptsSharedBridgeState() throws {
    let json = #"{"accounts":[{"profile":{"id":"11111111-1111-1111-1111-111111111111","displayName":"测试","email":"fixture@example.test"},"initials":"T","usage":{"resetCreditsRemaining":2,"resetCards":[{"id":"first","status":"available","resetType":"all","expiresAt":"2026-12-30T00:00:00+00:00"}]},"subscription":null,"planType":"free","subscriptionStatus":"free"}],"activeAccountID":null,"settings":{"autoResetEnabled":true,"quotaRefreshIntervalMinutes":1},"isMutating":false,"isAddingAccount":false,"activeIdentityConfirmed":true,"error":null}"#
    let state = try JSONDecoder().decode(MacSnapshot.self, from: Data(json.utf8))
    #expect(state.accounts.count == 1)
    #expect(state.accounts[0].subscription == nil)
    #expect(state.accounts[0].usage?.resetCards?.first?.id == "first")
    #expect(state.settings.quotaRefreshIntervalMinutes == 1)
    #expect(MacTime.window(3024000) == "5 周")
    #expect(MacTime.window(2592000) == "5 周")
    #expect(MacTime.window(604800) == "7 天")
    #expect(MacTime.window(18000) == "5 小时")
    #expect(MacTime.date("2026-12-04T12:01:00.1234567+00:00") != nil)
    #expect(MacTime.remaining("2026-12-04T12:01:00Z", now: MacTime.date("2026-12-04T12:00:00Z")!) == "剩余 1 分钟")
}
