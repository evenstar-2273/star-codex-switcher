import Foundation

// Like Cockpit's session banner, skipping this notice lasts until the app restarts.
struct AgCliGuide {
    private(set) var available = false
    private(set) var detected = false
    private(set) var dismissed = false

    mutating func update(_ ready: Bool?) {
        guard let ready else { return }
        detected = true
        available = ready
        if ready { dismissed = false }
    }

    mutating func skip() { dismissed = true }

    func isVisible(installing: Bool) -> Bool {
        installing || (detected && !available && !dismissed)
    }
}

enum AgProgress {
    static func text(for operation: String?, message: String? = nil) -> String? {
        let fallback: String
        switch operation {
        case "authorize", "authorizeSwitch": fallback = "正在准备浏览器授权…"
        case "import": fallback = "正在验证并导入账号…"
        case "local": fallback = "正在获取本地账号…"
        case "switch": fallback = "正在验证并切换 Antigravity 登录…"
        case "installCli": fallback = "正在下载并校验官方 agy…"
        default: return nil
        }
        guard let message, !message.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return fallback }
        return message
    }
}

struct AgQuota: Decodable, Sendable {
    let model: String
    let percent: Int
    let resetAt: Int
    let window: String

    var label: String {
        switch window.lowercased() {
        case "5h": "5 小时"
        case "weekly": "每周"
        case "": "剩余"
        default: window
        }
    }

    func countdown(at now: Date) -> String {
        guard resetAt > 0 else { return "—" }
        let minutes = Int(ceil((Double(resetAt) - now.timeIntervalSince1970) / 60))
        if minutes <= 0 { return "待刷新" }
        if minutes >= 1440 { return "\(minutes / 1440)天 \(minutes % 1440 / 60)小时" }
        if minutes >= 60 { return "\(minutes / 60)小时 \(minutes % 60)分" }
        return "\(minutes)分钟"
    }
}

// No credentials are included in this display model, even when exporting.
struct AgAccount: Decodable, Sendable, Identifiable {
    let id: UUID
    let email: String
    let name: String
    let plan: String
    let quotas: [AgQuota]
    let updatedAt: Int
    let current: Bool
    let note: String
    let tags: [String]
    let group: String
    let deletedAt: Int
    let error: String
    let needsAuth: Bool
    let lastUsed: Int
    let requiresVerification: Bool?
    let verificationUrl: String?
    let sealedNotePassword: String?
    let quotaSummaryStale: Bool?

    var hasNote: Bool { !note.isEmpty || sealedNotePassword?.isEmpty == false }
    var deleted: Bool { deletedAt > 0 }
    var canSwitch: Bool { !deleted && requiresVerification != true }
    var verificationLink: URL? {
        guard requiresVerification == true, let verificationUrl, let url = URL(string: verificationUrl),
              url.scheme == "https", url.user == nil, url.password == nil, url.port == nil || url.port == 443,
              let host = url.host?.lowercased(), host == "google.com" || host.hasSuffix(".google.com")
        else { return nil }
        return url
    }
    var tier: String { plan.isEmpty ? "未知" : plan.uppercased() }
    var periods: [AgQuota] {
        quotas.filter { !$0.window.isEmpty && !(tier == "FREE" && $0.window.lowercased() == "5h") }
    }
    var models: [String] { periods.map(\.model).reduce(into: []) { if !$0.contains($1) { $0.append($1) } } }
    func score(_ model: String = "") -> Int {
        let values = periods.filter { model.isEmpty || $0.model == model }
        guard !values.isEmpty else { return 0 }
        return Int((Double(values.map(\.percent).reduce(0, +)) / Double(values.count)).rounded())
    }

    func address(masked: Bool) -> String {
        guard masked else { return email }
        let parts = email.split(separator: "@", maxSplits: 1)
        guard parts.count == 2 else { return "***" }
        let host = parts[1].split(separator: ".")
        let domain = host.enumerated().map { index, part in
            index == host.count - 1 && host.count > 1 ? String(part) : "\(part.prefix(1))***"
        }.joined(separator: ".")
        let local = parts[0]
        let prefix = local.prefix(local.count > 3 ? 2 : 1)
        let suffix = local.count > 2 ? String(local.suffix(1)) : ""
        return "\(prefix)***\(suffix)@\(domain)"
    }

    static func time(_ timestamp: Int) -> String {
        guard timestamp > 0 else { return "暂无" }
        return Date(timeIntervalSince1970: Double(timestamp)).formatted(date: .numeric, time: .shortened)
    }
}

struct AgFilter: Equatable {
    enum Sort: Hashable {
        case overall, email, updated, switched, model(String), reset(String)
    }
    var search = ""
    var plans: Set<String> = []
    var tags: Set<String> = []
    var validOnly = false
    var group: String?
    var trash = false
    var sort = Sort.overall
    var descending = true

    func rows(_ accounts: [AgAccount]) -> [AgAccount] {
        let query = search.trimmingCharacters(in: .whitespacesAndNewlines)
        return accounts.filter { account in
            account.deleted == trash &&
            (group == nil || account.group == group) &&
            (query.isEmpty || account.email.localizedCaseInsensitiveContains(query) || account.note.localizedCaseInsensitiveContains(query)) &&
            (plans.isEmpty || plans.contains(account.tier)) &&
            (tags.isEmpty || !tags.isDisjoint(with: account.tags)) &&
            (!validOnly || (!account.needsAuth && account.requiresVerification != true && account.error.isEmpty))
        }.sorted { a, b in
            if sort != .switched && a.current != b.current { return a.current }
            if sort == .email { return descending ? a.email > b.email : a.email < b.email }
            let first = value(a), second = value(b)
            if first == second { return a.score() == b.score() ? a.email < b.email : (descending ? a.score() > b.score() : a.score() < b.score()) }
            guard let first else { return false }
            guard let second else { return true }
            return descending ? first > second : first < second
        }
    }

    private func value(_ account: AgAccount) -> Int? {
        switch sort {
        case .overall: account.score()
        case .email: nil
        case .updated: account.updatedAt > 0 ? account.updatedAt : nil
        case .switched: account.lastUsed > 0 ? account.lastUsed : nil
        case .model(let name): account.score(name)
        case .reset(let name): account.periods.filter { $0.model == name && $0.resetAt > 0 }.map(\.resetAt).min()
        }
    }
}

struct AgEdit: Encodable {
    var note: String?
    var sealedNotePassword: String?
    var tags: [String]?
    var group: String?

    func json() throws -> String {
        String(decoding: try JSONEncoder().encode(self), as: UTF8.self)
    }
}
