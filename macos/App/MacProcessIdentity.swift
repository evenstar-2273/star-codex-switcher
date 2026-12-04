import Foundation
import Darwin

// Decode the kernel's NUL-delimited argv/environment rather than splitting paths
// with spaces. Only CODEX_HOME leaves this function; never log process environments.
enum MacProcessIdentity {
    struct Identity: Sendable { let executable: String; let arguments: [String]; let home: String? }
    static func home(pid: Int32) throws -> String? {
        try inspect(pid: pid).home
    }
    static func inspect(pid: Int32) throws -> Identity {
        var limit: Int32 = 0
        var size = MemoryLayout<Int32>.size
        var maximum: [Int32] = [CTL_KERN, KERN_ARGMAX]
        guard sysctl(&maximum, 2, &limit, &size, nil, 0) == 0, limit > 0, limit <= 16 * 1024 * 1024 else { throw failure }
        var bytes = [UInt8](repeating: 0, count: Int(limit))
        var query: [Int32] = [CTL_KERN, KERN_PROCARGS2, pid]
        size = bytes.count
        let result = bytes.withUnsafeMutableBytes { sysctl(&query, 3, $0.baseAddress, &size, nil, 0) }
        guard result == 0, size <= bytes.count else { throw failure }
        return try decodeIdentity(Array(bytes.prefix(size)))
    }
    static func decode(_ bytes: [UInt8]) throws -> String? {
        try decodeIdentity(bytes).home
    }
    static func decodeIdentity(_ bytes: [UInt8]) throws -> Identity {
        guard bytes.count >= 4 else { throw failure }
        let count = bytes.prefix(4).enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << ($1.offset * 8) }
        guard count > 0, count < 65536 else { throw failure }
        var offset = 4
        func next() throws -> String {
            guard offset < bytes.count, let end = bytes[offset...].firstIndex(of: 0) else { throw failure }
            defer { offset = end + 1 }
            guard let text = String(bytes: bytes[offset..<end], encoding: .utf8) else { throw failure }
            return text
        }
        let executable = try next()
        while offset < bytes.count && bytes[offset] == 0 { offset += 1 }
        var arguments: [String] = []
        for _ in 0..<count { arguments.append(try next()) }
        var home: String?
        while offset < bytes.count && bytes[offset] != 0 {
            let environment = try next()
            if environment.hasPrefix("CODEX_HOME=") { home = String(environment.dropFirst("CODEX_HOME=".count)) }
        }
        return Identity(executable: executable, arguments: arguments, home: home)
    }
    static func bundledExecutables(_ bundle: String) -> [String] {
        [bundle + "/Contents/Resources/codex", bundle + "/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex"]
    }
    // Cockpit's direct app-server rules, applied to kernel argv without lossy
    // shell tokenization. Reject exec/daemon and unrelated bundled helpers.
    static func isDirectAppServer(_ identity: Identity, bundle: String) -> Bool {
        guard bundledExecutables(bundle).contains(identity.executable) else { return false }
        let args = Array(identity.arguments.dropFirst())
        var index = 0
        while index < args.count {
            let arg = args[index]
            if arg == "app-server" { return !args.dropFirst(index + 1).contains("daemon") }
            if ["-c", "--config", "--enable", "--disable"].contains(arg) {
                guard index + 1 < args.count, !args[index + 1].isEmpty, !args[index + 1].hasPrefix("-") else { return false }
                index += 2
            } else if ["--config=", "--enable=", "--disable=", "-c"].contains(where: { arg.hasPrefix($0) && arg.count > $0.count }) {
                index += 1
            } else { return false }
        }
        return false
    }
    static func resolvedHome(_ home: String?) throws -> String {
        let value = home.flatMap { $0.isEmpty ? nil : $0 } ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".codex").path
        guard value.hasPrefix("/") else { throw MacFailure(message: "CODEX_HOME 必须使用完整目录路径，请检查后重试。") }
        return URL(fileURLWithPath: value).standardizedFileURL.resolvingSymlinksInPath().path
    }
    private static var failure: MacFailure { MacFailure(message: "无法确认 Codex 使用的账号目录，已停止切换。请手动关闭 Codex 后重试。") }
}
