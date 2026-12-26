import AppKit
import Combine
import Foundation
import ServiceManagement

@MainActor
final class MacModel: ObservableObject {
    @Published var state = MacSnapshot()
    @Published var presentation: [UUID: MacPresentation] = [:]
    @Published var error: String?
    @Published var ready = false
    @Published var refreshes = Set<UUID>()
    @Published var refreshAll = false
    @Published var feedback: [UUID: String] = [:]
    @Published var progress: MacProgress?
    @Published var switching: UUID?
    @Published var showAntigravity = false
    @Published private(set) var agAccounts: [AgAccount] = []
    @Published var agCliGuide = AgCliGuide()
    @Published private(set) var agOperation: String?
    @Published private(set) var agProgress: String?
    @Published private(set) var agRefreshes = Set<UUID>()
    private var queuedAgRefreshes = Set<UUID>()
    @Published var agMessage: String?
    @Published var agError: String?
    @Published var order: [String] = UserDefaults.standard.stringArray(forKey: "accountOrder") ?? []
    @Published var accent = UserDefaults.standard.string(forKey: "accent") ?? "purple"
    @Published var theme = UserDefaults.standard.string(forKey: "theme") ?? "system"
    let updater = MacUpdater()
    private var process: Process?
    private var input: FileHandle?
    private var nextID = 0
    private var pending: [Int: CheckedContinuation<MacReply, Error>] = [:]
    private var reader: Task<Void, Never>?
    private var progressDismissal: Task<Void, Never>?
    private var updaterObservation: AnyCancellable?
    private var accountOperation: Bool { state.isMutating || state.isAddingAccount || agOperation != nil }
    var foreground: Bool { accountOperation || updater.isInstalling }
    var trayPercent: Int? {
        guard let id = state.activeAccountID, let windows = presentation[id]?.windows else { return nil }
        let seconds = state.settings.statusBarUsageWindow == "weekly" ? 604800 : 18000
        return windows.first(where: { $0.seconds == seconds })?.remainingPercent ?? windows.first?.remainingPercent
    }
    var accounts: [MacAccount] {
        let indices = Dictionary(order.enumerated().map { ($0.element, $0.offset) }, uniquingKeysWith: { first, _ in first })
        return state.accounts.sorted { a, b in
            if (a.id == state.activeAccountID) != (b.id == state.activeAccountID) { return a.id == state.activeAccountID }
            let ai = indices[a.id.uuidString] ?? Int.max, bi = indices[b.id.uuidString] ?? Int.max
            return ai == bi ? a.profile.displayName.localizedStandardCompare(b.profile.displayName) == .orderedAscending : ai < bi
        }
    }
    func start() {
        guard process == nil else { return }
        updaterObservation = updater.objectWillChange.sink { [weak self] in Task { @MainActor in self?.objectWillChange.send() } }
        let app = Process(); let output = Pipe(); let incoming = Pipe()
        app.executableURL = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/StarSwitcherBackend.app/Contents/MacOS/StarSwitcherBridge")
        app.standardInput = incoming; app.standardOutput = output; app.standardError = FileHandle.nullDevice
        do { try app.run() } catch { self.error = "无法启动账号组件，请重新安装此芯片对应的版本。"; return }
        process = app; input = incoming.fileHandleForWriting
        reader = Task { [weak self] in
            do { for try await line in output.fileHandleForReading.bytes.lines { self?.receive(line) } }
            catch { self?.error = "账号服务连接中断，请重新打开应用。" }
            guard let self else { return }; ready = false
            if input != nil && error == nil { error = "账号服务已停止，请重新打开应用。" }
            for continuation in pending.values { continuation.resume(throwing: MacFailure(message: "账号服务已停止，请重新打开应用。")) }; pending.removeAll()
        }
        updater.start()
    }
    private func write(_ message: [String: Any]) throws {
        guard let input else { throw MacFailure(message: "账号服务尚未启动。") }
        do {
            var data = try JSONSerialization.data(withJSONObject: message)
            guard data.count <= 8 * 1024 * 1024 else { throw MacFailure(message: "导入内容过大，请分批导入。") }
            data.append(10); try input.write(contentsOf: data)
        } catch let failure as MacFailure {
            throw failure
        } catch { throw MacFailure(message: "账号服务连接已中断，请重新打开应用。") }
    }
    func request(_ command: String, account: UUID? = nil, text: String? = nil, value: Bool? = nil, format: String? = nil) async throws -> MacReply {
        var message: [String: Any] = ["command": command]
        if let account { message["accountID"] = account.uuidString }; if let text { message["text"] = text }
        if let value { message["value"] = value }; if let format { message["format"] = format }
        return try await send(message)
    }
    private func send(_ fields: [String: Any]) async throws -> MacReply {
        nextID += 1; let id = nextID
        var message = fields; message["id"] = id
        return try await withCheckedThrowingContinuation { continuation in
            pending[id] = continuation
            do { try write(message) } catch { pending.removeValue(forKey: id)?.resume(throwing: error) }
        }
    }
    private func refreshSavedAccounts(_ ids: [UUID]) {
        guard !ids.isEmpty else { return }
        Task { [weak self] in
            // Saving already succeeded. Quota failures belong on the cards, not in the add dialog.
            _ = try? await self?.agRequest("refresh", ids: ids, background: true)
        }
    }

    @discardableResult
    func agRequest(_ action: String, ids: [UUID] = [], text: String? = nil, background: Bool = false) async throws -> String? {
        guard ready else { throw MacFailure(message: "账号服务尚未就绪，请稍后重试。") }
        var request: [String: Any] = ["command": "antigravity", "action": action]
        if action != "installCli" { request["ids"] = ids.map(\.uuidString) }
        if let text { request["text"] = text }
        if action == "cancel" { _ = try await send(request); return nil }
        let refreshing = action == "refresh"
        let quiet = refreshing && background
        guard !foreground || quiet else { throw MacFailure(message: "请等待当前账号操作完成。") }
        var targets = Set(ids)
        if refreshing {
            // A request already in flight may use the credentials from before reauthorization.
            if quiet { queuedAgRefreshes.formUnion(targets.intersection(agRefreshes)) }
            targets.subtract(agRefreshes)
            guard !targets.isEmpty else { return nil }
            request["ids"] = targets.map(\.uuidString)
            agRefreshes.formUnion(targets)
        } else {
            agOperation = action
            agProgress = AgProgress.text(for: action)
            updater.accountOperationInProgress = true
        }
        if !quiet { agError = nil; agMessage = nil }
        defer {
            if refreshing {
                agRefreshes.subtract(targets)
                let next = queuedAgRefreshes.intersection(targets)
                queuedAgRefreshes.subtract(next)
                refreshSavedAccounts(Array(next))
            } else {
                agOperation = nil
                agProgress = nil
                updater.accountOperationInProgress = accountOperation
            }
        }
        let reply: MacReply
        do { reply = try await send(request) }
        catch {
            // A switch can discover a revoked login, and a cancelled browser flow may already have saved a login.
            if ["switch", "authorizeSwitch", "authorize", "import", "local", "installCli"].contains(action) {
                if let latest = try? await send(["command": "antigravity", "action": "list", "ids": [String]()]) {
                    agAccounts = latest.accounts ?? agAccounts
                    agCliGuide.update(latest.cliAvailable)
                }
            }
            throw error
        }
        guard let accounts = reply.accounts else { throw MacFailure(message: "账号列表无法读取，请重试。") }
        agAccounts = accounts
        agCliGuide.update(reply.cliAvailable)
        if !refreshing { agMessage = reply.message }
        refreshSavedAccounts(reply.savedRefreshTargets(for: action))
        return reply.content
    }
    private var observingAg = false
    func observeAg() async {
        guard !observingAg, showAntigravity, ready, !foreground, !agAccounts.isEmpty, agRefreshes.isEmpty else { return }
        observingAg = true
        defer { observingAg = false }
        let previous = agAccounts.first(where: \.current)?.id
        guard let result = try? await send(["command":"antigravity", "action":"syncActive", "ids":[String]()]),
              let accounts = result.accounts, !foreground, showAntigravity, agRefreshes.isEmpty,
              previous == agAccounts.first(where: \.current)?.id,
              previous != accounts.first(where: \.current)?.id else { return }
        agAccounts = accounts
    }

    func run(_ command: String, account: UUID? = nil, text: String? = nil, value: Bool? = nil) {
        Task {
            let handoff = command == "switch" || command == "restart" || command == "authorizeSwitch" || command == "resumeRetry"
            do {
                _ = try await request(command, account: account, text: text, value: value)
                if handoff && progress?.percent != 100 && progress?.activity != "reauthorize" { progress = nil }
            } catch {
                if handoff { progress = nil }
                self.error = error.localizedDescription
            }
        }
    }
    func refresh(_ id: UUID? = nil) {
        if let id { guard refreshes.insert(id).inserted else { return } } else { guard !refreshAll else { return }; refreshAll = true }
        Task {
            defer { if let id { refreshes.remove(id) } else { refreshAll = false } }
            do {
                _ = try await request("refresh", account: id)
                let time = Date().formatted(date: .omitted, time: .shortened)
                for account in state.accounts where id == nil || account.id == id {
                    feedback[account.id] = presentation[account.id]?.error == nil ? "刷新成功 · \(time)" : "刷新未完成 · \(time)"
                }
            } catch { self.error = error.localizedDescription }
        }
    }
    private func decode<T: Decodable>(_ value: Any, as type: T.Type) throws -> T { try JSONDecoder().decode(type, from: JSONSerialization.data(withJSONObject: value)) }
    private func receive(_ line: String) {
        do {
            guard let data = line.data(using: .utf8), let message = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
            switch message["kind"] as? String {
            case "state":
                let first = !ready
                state = try decode(message["state"]!, as: MacSnapshot.self)
                let rows = try decode(message["presentation"]!, as: [MacPresentation].self)
                presentation = Dictionary(uniqueKeysWithValues: rows.map { ($0.id, $0) }); ready = true
                updater.accountOperationInProgress = accountOperation
                if first { run("accent", text: accent) }
                if first && CommandLine.arguments.contains("--smoke-test") { finishSmokeCheck() }
            case "completed":
                guard let id = message["id"] as? Int, let continuation = pending.removeValue(forKey: id) else { return }
                if let failure = message["error"] as? String { continuation.resume(throwing: MacFailure(message: failure)) }
                else {
                    do { continuation.resume(returning: try decode(message["result"] as? [String: Any] ?? [:], as: MacReply.self)) }
                    catch { continuation.resume(throwing: MacFailure(message: "账号服务返回的数据无法识别，请重试。")) }
                }
            case "agProgress":
                agProgress = AgProgress.text(for: agOperation, message: message["message"] as? String)
            case "quotaSwitch":
                guard !foreground, !showAntigravity, progress == nil, switching == nil,
                      let text = message["accountID"] as? String, let target = UUID(uuidString: text),
                      let ticket = message["ticket"] as? String,
                      let window = NSApp.windows.first(where: { $0.title == "Star Codex Switcher" && $0.attachedSheet == nil }) else { return }
                window.makeKeyAndOrderFront(nil)
                NSApp.activate(ignoringOtherApps: true)
                run("switch", account: target, text: ticket)
            case "progress":
                progressDismissal?.cancel(); progress = try decode(message["progress"]!, as: MacProgress.self)
                if progress?.activity == "cancelled" { progress = nil; return }
                if progress?.percent == 100 && progress?.needsReview != true { progressDismissal = Task { try? await Task.sleep(for: .milliseconds(2500)); if !Task.isCancelled { progress = nil } } }
            case "platform":
                guard let id = message["id"] as? Int, let method = message["method"] as? String else { return }
                Task {
                    do {
                        let port = message["port"] as? Int ?? 0
                        var response: [String: Any] = ["command": "platformReply", "id": id]
                        switch method {
                        case "closeDesktop": try await MacDesktop.close()
                        case "openDesktop": try await MacDesktop.open(port: port)
                        case "inspectDesktop": response["status"] = try await MacDesktop.inspect(port: port)
                        default: throw MacFailure(message: "无法识别桌面操作。")
                        }
                        try write(response)
                    }
                    catch { try? write(["command": "platformReply", "id": id, "error": error.localizedDescription]) }
                }
            case "fatal": error = message["error"] as? String
            default: break
            }
        } catch { self.error = "账号服务返回的数据无法识别，请重新打开应用。" }
    }
    func move(_ id: UUID, before other: UUID) {
        var ids = accounts.map { $0.id.uuidString }; ids.removeAll { $0 == id.uuidString }
        ids.insert(id.uuidString, at: ids.firstIndex(of: other.uuidString) ?? ids.endIndex)
        order = ids; UserDefaults.standard.set(ids, forKey: "accountOrder")
    }
    func saveAppearance() { UserDefaults.standard.set(accent, forKey: "accent"); UserDefaults.standard.set(theme, forKey: "theme"); run("accent", text: accent) }
    private func finishSmokeCheck() {
        guard let report = ProcessInfo.processInfo.environment["STAR_MAC_SMOKE_REPORT"],
              let data = ProcessInfo.processInfo.environment["CODEX_SWITCHER_DATA_HOME"],
              let home = ProcessInfo.processInfo.environment["CODEX_HOME"] else { return }
        let root = URL(fileURLWithPath: data).deletingLastPathComponent()
        guard root.lastPathComponent.hasPrefix("star-mac-smoke-"),
              URL(fileURLWithPath: home).deletingLastPathComponent() == root,
              URL(fileURLWithPath: report).deletingLastPathComponent() == root else { return }
        Task {
            try? await Task.sleep(for: .seconds(2))
            do { try await agRequest("list") }
            catch { agError = error.localizedDescription }
            let result: [String: Any] = ["ready": ready, "accounts": state.accounts.count, "antigravity": agAccounts.count,
                                         "backendPID": process?.processIdentifier ?? 0, "error": (state.error ?? error ?? agError) as Any? ?? NSNull()]
            if let bytes = try? JSONSerialization.data(withJSONObject: result) { try? bytes.write(to: URL(fileURLWithPath: report), options: .atomic) }
            NSApp.terminate(nil)
        }
    }
    func stop() { try? input?.close(); input = nil }
}
