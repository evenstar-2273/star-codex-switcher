import Foundation

struct MacProfile: Decodable, Identifiable { let id: UUID; let displayName: String; let email: String? }
struct MacCredit: Decodable, Identifiable { let id: String; let status: String; let resetType: String; let expiresAt: String?; let grantedAt: String? }
struct MacQuota: Decodable { let seconds: Int; let remainingPercent: Int; let resetsAt: String? }
struct MacUsage: Decodable { let resetCreditsRemaining: Int?; let resetCreditsExpireAt: String?; let resetCards: [MacCredit]?; let pendingCardId: String? }
struct MacSubscription: Decodable { let activeUntil: String; let isVerified: Bool }
struct MacAccount: Decodable, Identifiable {
    let profile: MacProfile; let initials: String; let usage: MacUsage?; let usageError: String?
    let subscription: MacSubscription?; let planType: String?; let subscriptionStatus: String
    var id: UUID { profile.id }
}
struct MacPreferences: Decodable {
    var automaticSessionRepair = true
    var autoResetEnabled = false
    var quotaRefreshIntervalMinutes = 5
    var showsMenuBarPercentage = true
    var statusBarUsageWindow = "fiveHour"
    init() {}
    private enum CodingKeys: String, CodingKey { case automaticSessionRepair, autoResetEnabled, quotaRefreshIntervalMinutes, showsMenuBarPercentage, statusBarUsageWindow }
    init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        automaticSessionRepair = try values.decodeIfPresent(Bool.self, forKey: .automaticSessionRepair) ?? true
        autoResetEnabled = try values.decodeIfPresent(Bool.self, forKey: .autoResetEnabled) ?? false
        quotaRefreshIntervalMinutes = try values.decodeIfPresent(Int.self, forKey: .quotaRefreshIntervalMinutes) ?? 5
        showsMenuBarPercentage = try values.decodeIfPresent(Bool.self, forKey: .showsMenuBarPercentage) ?? true
        statusBarUsageWindow = try values.decodeIfPresent(String.self, forKey: .statusBarUsageWindow) ?? "fiveHour"
    }
}
struct MacSnapshot: Decodable {
    var accounts: [MacAccount] = []; var activeAccountID: UUID?; var settings = MacPreferences()
    var isMutating = false; var isAddingAccount = false; var activeIdentityConfirmed = true; var error: String?
}
struct MacBadge: Decodable { let key: String; let label: String; let background: String; let foreground: String; let border: String }
struct MacPresentation: Decodable, Identifiable { let id: UUID; let badge: MacBadge; let windows: [MacQuota]; let authenticationFailed: Bool; let error: String?; let reset: String }
struct MacProgress: Decodable { let percent: Int; let message: String; let notice: String?; let activity: String? }
struct MacReply: Decodable, Sendable {
    var content: String?
    var preview: String?
    var accounts: [AgAccount]?
    var message: String?
    var cliAvailable: Bool?
    var refreshIds: [UUID]?

    func savedRefreshTargets(for action: String) -> [UUID] {
        guard ["authorize", "import", "local"].contains(action), let refreshIds, !refreshIds.isEmpty else { return [] }
        let requested = Set(refreshIds)
        return (accounts ?? []).filter { !$0.deleted && requested.contains($0.id) }.map(\.id)
    }
}

enum MacTime {
    static func date(_ text: String?) -> Date? {
        guard let text else { return nil }
        let format = ISO8601DateFormatter(); format.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return format.date(from: text) ?? ISO8601DateFormatter().date(from: text)
    }
    static func display(_ value: String?, full: Bool = false) -> String {
        guard let date = date(value) else { return "待确认" }
        let formatter = DateFormatter(); formatter.dateFormat = full ? "yyyy-MM-dd HH:mm" : "MM-dd HH:mm"
        return formatter.string(from: date)
    }
    static func remaining(_ value: String?, now: Date) -> String {
        guard let date = date(value) else { return "时间未知" }
        let minutes = Int(ceil(date.timeIntervalSince(now) / 60))
        if minutes <= 0 { return "已到期，待刷新" }
        if minutes >= 1440 { return "剩余 \(minutes / 1440) 天 \((minutes % 1440) / 60) 小时" }
        if minutes >= 60 { return "剩余 \(minutes / 60) 小时 \(minutes % 60) 分钟" }
        return "剩余 \(minutes) 分钟"
    }
    static func window(_ seconds: Int) -> String {
        if seconds == 604800 { return "7 天" }
        let (unit, label) = seconds >= 604800 ? (604800, "周")
            : seconds >= 86400 ? (86400, "天") : seconds >= 3600 ? (3600, "小时") : (60, "分钟")
        return "\(1 + (max(1, seconds) - 1) / unit) \(label)"
    }
}
