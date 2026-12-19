import CryptoKit
import Foundation
import Security

// The bridge receives only a sealed value. The application key is separate
// from the desktop client's login and never leaves the local Keychain.
struct AgNoteVault {
    let service: String
    init(service: String = "StarCodexSwitcher.Antigravity.Notes") { self.service = service }

    private func key(create: Bool) throws -> SymmetricKey {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: "note-key-v1"
        ]
        var read = query
        read[kSecReturnData as String] = true
        read[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(read as CFDictionary, &result)
        if status == errSecSuccess, let bytes = result as? Data, bytes.count == 32 {
            return SymmetricKey(data: bytes)
        }
        if create && status == errSecItemNotFound {
            let fresh = SymmetricKey(size: .bits256)
            var item = query
            item[kSecValueData as String] = fresh.withUnsafeBytes { Data($0) }
            let added = SecItemAdd(item as CFDictionary, nil)
            if added == errSecSuccess { return fresh }
            if added == errSecDuplicateItem { return try key(create: false) }
        }
        throw MacFailure(message: "无法访问备注密码，请检查本机钥匙串权限。")
    }

    func seal(_ value: String, id: UUID) throws -> String {
        guard !value.isEmpty else { return "" }
        guard value.utf16.count <= 1024 else { throw MacFailure(message: "密码最多可填写 1024 个字符。") }
        let box = try AES.GCM.seal(Data(value.utf8), using: key(create: true), authenticating: Data(id.uuidString.utf8))
        guard let data = box.combined else { throw MacFailure(message: "无法加密密码，请重试。") }
        return "mac1:" + data.base64EncodedString()
    }

    func open(_ value: String?, id: UUID) throws -> String {
        guard let value, !value.isEmpty else { return "" }
        guard value.hasPrefix("mac1:"), let bytes = Data(base64Encoded: String(value.dropFirst(5))) else {
            throw MacFailure(message: "本机无法解锁原密码。")
        }
        let box = try AES.GCM.SealedBox(combined: bytes)
        let data = try AES.GCM.open(box, using: key(create: false), authenticating: Data(id.uuidString.utf8))
        return String(decoding: data, as: UTF8.self)
    }
}
