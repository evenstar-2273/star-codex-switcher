#if os(macOS)
import CryptoKit
import Foundation
import Security
import Darwin

/// Official Codex storage selection, matching Cockpit's file/keyring/auto policy.
/// Security.framework keeps credentials out of command arguments and logs.
public enum MacCredentialStore {
    public enum Mode: String { case file, keyring, auto, ephemeral }
    public struct Failure: LocalizedError {
        let message: String
        public var errorDescription: String? { message }
    }
    public static func mode(_ home: URL) throws -> Mode {
        let path = MacStoragePaths.root(home).appendingPathComponent("config.toml")
        try rejectLinks(path)
        guard FileManager.default.fileExists(atPath: path.path) else { return .file }
        let bytes = try Data(contentsOf: path)
        guard bytes.count <= 1024 * 1024, let text = String(data: bytes, encoding: .utf8) else { throw failure("Codex 配置无法读取。") }
        return try parseMode(text)
    }
    public static func parseMode(_ text: String) throws -> Mode {
        let content = text.first == "\u{FEFF}" ? String(text.dropFirst()) : text
        for raw in content.components(separatedBy: .newlines) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.hasPrefix("[") { break }
            guard line.range(of: "^cli_auth_credentials_store\\s*=", options: .regularExpression) != nil else { continue }
            let expression = try NSRegularExpression(pattern: "^cli_auth_credentials_store\\s*=\\s*(['\"])(file|keyring|auto|ephemeral)\\1\\s*(?:#.*)?$")
            guard let match = expression.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)),
                  let range = Range(match.range(at: 2), in: line), let mode = Mode(rawValue: String(line[range])) else { throw failure("无法识别 Codex 的凭据存储配置，已保留原登录。") }
            return mode
        }
        return .file
    }
    public static func handles(_ home: URL) throws -> Bool {
        switch try mode(home) {
        case .file: return false
        case .keyring, .auto: return true
        case .ephemeral: throw failure("Codex 正在使用临时登录模式，无法保存切换结果；原登录已保留。")
        }
    }
    public static func accountKey(_ home: URL) -> String {
        let path = MacStoragePaths.root(home).path
        return "cli|" + String(SHA256.hash(data: Data(path.utf8)).map { String(format: "%02x", $0) }.joined().prefix(16))
    }
    private static func query(_ home: URL) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: "Codex Auth", kSecAttrAccount as String: accountKey(home)]
    }
    public static func read(_ home: URL) throws -> Data? {
        let home = MacStoragePaths.root(home)
        try rejectLinks(home)
        let storage = try mode(home)
        guard storage == .keyring || storage == .auto else { throw failure("凭据存储配置已改变，请重试。") }
        var query = query(home); query[kSecReturnData as String] = true; query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound {
            if storage == .auto {
                let file = home.appendingPathComponent("auth.json"); try rejectLinks(file)
                guard FileManager.default.fileExists(atPath: file.path) else { return nil }
                let bytes = try Data(contentsOf: file)
                guard bytes.count <= 1024 * 1024 else { throw failure("登录文件过大，请检查后重试。") }
                return bytes
            }
            return nil
        }
        guard status == errSecSuccess, let bytes = result as? Data, bytes.count <= 1024 * 1024 else { throw keychainFailure(status) }
        return bytes
    }
    public static func write(_ bytes: Data, home: URL) throws {
        let home = MacStoragePaths.root(home)
        try rejectLinks(home)
        guard try handles(home), bytes.count <= 1024 * 1024 else { throw failure("无法保存登录凭据。") }
        _ = try JSONSerialization.jsonObject(with: bytes)
        try rejectLinks(home.appendingPathComponent("auth.json"))
        let query = query(home)
        var status = SecItemUpdate(query as CFDictionary, [kSecValueData as String: bytes] as CFDictionary)
        if status == errSecItemNotFound {
            var item = query; item[kSecValueData as String] = bytes
            status = SecItemAdd(item as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw keychainFailure(status) }
        // Match Cockpit/official Codex: once Keychain is authoritative, an old
        // auth.json must not resurrect the previous login when that item is gone.
        try removeFallbackFile(home)
    }
    public static func remove(_ home: URL) throws {
        let home = MacStoragePaths.root(home)
        try rejectLinks(home)
        guard try handles(home) else { throw failure("凭据存储配置已改变，请重试。") }
        let status = SecItemDelete(query(home) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw keychainFailure(status) }
        if try mode(home) == .auto {
            try removeFallbackFile(home)
        }
    }
    private static func removeFallbackFile(_ home: URL) throws {
        let file = home.appendingPathComponent("auth.json")
        try rejectLinks(file)
        // unlink can only remove this file; unlike removeItem it never recursively
        // removes a directory if auth.json has been replaced with one.
        if Darwin.unlink(file.path) != 0 && errno != ENOENT {
            throw failure("无法清理旧登录文件，切换未完成。请检查 Codex 目录权限后重试。")
        }
    }
    private static func keychainFailure(_ status: OSStatus) -> Failure {
        failure("无法访问 Codex 的系统钥匙串（\(status)），请在系统提示中允许访问后重试；未使用旧登录文件代替。")
    }
    private static func failure(_ message: String) -> Failure { Failure(message: message) }
    private static func rejectLinks(_ url: URL) throws {
        var path = url.path
        while path != "/" && !path.isEmpty {
            let attributes = try? FileManager.default.attributesOfItem(atPath: path)
            if attributes?[.type] as? FileAttributeType == .typeSymbolicLink { throw failure("账号目录内部不能使用符号链接。") }
            path = (path as NSString).deletingLastPathComponent
        }
    }
    public static func bridge() {
        do {
            guard let line = readLine(), line.utf8.count < 2 * 1024 * 1024,
                  let request = try JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any],
                  let path = request["home"] as? String, path.hasPrefix("/"), let operation = request["operation"] as? String else { throw failure("凭据操作参数无效。") }
            let home = URL(fileURLWithPath: path)
            var response: [String: Any] = ["ok": true]
            switch operation {
            case "read": if let bytes = try read(home) { response["bytes"] = bytes.base64EncodedString() }
            case "write":
                guard let value = request["bytes"] as? String, let bytes = Data(base64Encoded: value) else { throw failure("凭据操作参数无效。") }
                try write(bytes, home: home)
            case "delete": try remove(home)
            default: throw failure("不支持此凭据操作。")
            }
            print(String(decoding: try JSONSerialization.data(withJSONObject: response), as: UTF8.self))
        } catch {
            let message = (error as? Failure)?.message ?? "无法访问系统凭据存储，请检查权限后重试。"
            let response = try! JSONSerialization.data(withJSONObject: ["error": message])
            print(String(decoding: response, as: UTF8.self))
        }
    }
}
#endif
