import Foundation
import Darwin

// Decode the kernel's NUL-delimited argv/environment rather than splitting paths
// with spaces. Only CODEX_HOME leaves this function; never log process environments.
enum MacProcessIdentity {
    static func home(pid: Int32) throws -> String? {
        var limit: Int32 = 0
        var size = MemoryLayout<Int32>.size
        var maximum: [Int32] = [CTL_KERN, KERN_ARGMAX]
        guard sysctl(&maximum, 2, &limit, &size, nil, 0) == 0, limit > 0, limit <= 16 * 1024 * 1024 else { throw failure }
        var bytes = [UInt8](repeating: 0, count: Int(limit))
        var query: [Int32] = [CTL_KERN, KERN_PROCARGS2, pid]
        size = bytes.count
        let result = bytes.withUnsafeMutableBytes { sysctl(&query, 3, $0.baseAddress, &size, nil, 0) }
        guard result == 0, size <= bytes.count else { throw failure }
        return try decode(Array(bytes.prefix(size)))
    }
    static func decode(_ bytes: [UInt8]) throws -> String? {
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
        _ = try next() // executable path
        while offset < bytes.count && bytes[offset] == 0 { offset += 1 }
        for _ in 0..<count { _ = try next() }
        while offset < bytes.count && bytes[offset] != 0 {
            let environment = try next()
            if environment.hasPrefix("CODEX_HOME=") { return String(environment.dropFirst("CODEX_HOME=".count)) }
        }
        return nil
    }
    static func resolvedHome(_ home: String?) throws -> String {
        let value = home.flatMap { $0.isEmpty ? nil : $0 } ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".codex").path
        guard value.hasPrefix("/") else { throw MacFailure(message: "CODEX_HOME 必须使用完整目录路径，请检查后重试。") }
        return URL(fileURLWithPath: value).standardizedFileURL.resolvingSymlinksInPath().path
    }
    private static var failure: MacFailure { MacFailure(message: "无法确认 Codex 使用的账号目录，已停止切换。请手动关闭 Codex 后重试。") }
}
