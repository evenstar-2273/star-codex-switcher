import AppKit
import ServiceManagement
import SwiftUI
import UniformTypeIdentifiers

struct MacPanel: View {
    @ObservedObject var model: MacModel
    let panel: String
    let selection: UUID?
    let close: () -> Void
    @State private var text = ""
    @State private var format = "Star"
    @State private var content = ""
    @State private var preview = ""
    @State private var reveal = false
    @State private var message = ""
    @State private var busy = false
    @State private var selectedCard: String?
    @State private var interval = 5
    @State private var custom = "5"
    @State private var launchAtLogin = SMAppService.mainApp.status == .enabled
    private var account: MacAccount? { model.state.accounts.first { $0.id == selection } }
    private var title: String { switch panel { case "add": selection == nil ? "添加账号" : "重新授权"; case "import": "导入账号"; case "export": "导出账号"; case "reset": "使用重置卡"; case "sort": "账号排序"; default: "设置" } }
    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            HStack { Text(title).font(.title.bold()); Spacer(); Button("关闭") { close() }.disabled(busy || model.state.isAddingAccount) }
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    switch panel {
                    case "add": addView
                    case "import": importView
                    case "export": exportView
                    case "reset": resetView
                    case "sort": sortView
                    default: settingsView
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }
            if !message.isEmpty { Text(message).font(.callout).foregroundStyle(message.hasPrefix("已") ? .green : .orange).textSelection(.enabled) }
            if busy { ProgressView("正在处理…") }
        }.padding(28).frame(width: 640, height: panel == "reset" || panel == "settings" ? 590 : 500)
            .interactiveDismissDisabled(busy || model.state.isAddingAccount)
            .onAppear {
                let minutes = model.state.settings.quotaRefreshIntervalMinutes
                custom = String(max(1, minutes)); interval = [0, 2, 5, 10, 15].contains(minutes) ? minutes : -1
                if panel == "reset" { selectedCard = account?.usage?.pendingCardId ?? cards(at: Date()).first?.id }
                if panel == "export" { loadExport() }
            }
            .onChange(of: model.state.isAddingAccount) { old, new in
                if panel == "add" && old && !new { if let error = model.state.error { message = error } else { close() } }
            }
    }
    private var addView: some View {
        VStack(alignment: .leading, spacing: 22) {
            Text(selection == nil ? "使用官方浏览器授权添加账号，无需安装 Codex 命令行。" : "授权后会更新这个账号的凭据，保留账号记录与排序。请使用同一用户及工作区。")
            if model.state.isAddingAccount {
                ProgressView("正在等待浏览器授权…")
                Button("取消添加") { perform { _ = try await model.request("cancelAdd"); close() } }
            } else {
                Button { model.run("add", account: selection) } label: { Label("浏览器授权", systemImage: "globe").frame(maxWidth: .infinity).padding(8) }.buttonStyle(.borderedProminent).disabled(busy)
                if selection == nil {
                    Divider(); Text("从这台电脑当前的 Codex 登录中获取账号。").foregroundStyle(.secondary)
                    Button { perform { _ = try await model.request("register"); if let error = model.state.error { throw MacFailure(message: error) }; close() } } label: { Label("获取本地账号", systemImage: "internaldrive").frame(maxWidth: .infinity).padding(8) }.disabled(busy)
                }
            }
        }
    }
    private var importView: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("粘贴账号 JSON 或 auth.json，支持多个账号及四种导出格式。")
            TextEditor(text: $text).font(.system(.body, design: .monospaced)).frame(height: 240).border(.secondary.opacity(0.3))
            HStack {
                Button("选择文件") {
                    let picker = NSOpenPanel(); picker.allowedContentTypes = [.json]; picker.allowsMultipleSelection = true
                    guard picker.runModal() == .OK else { return }
                    do {
                        var items: [Any] = []
                        for url in picker.urls {
                            let data = try Data(contentsOf: url); guard data.count < 8 * 1024 * 1024 else { throw MacFailure(message: "文件过大，请分批导入。") }
                            let object = try JSONSerialization.jsonObject(with: data)
                            // Preserve nested export containers for the shared parser.
                            if picker.urls.count == 1 { text = String(decoding: data, as: UTF8.self); return }
                            if let array = object as? [Any] { items += array }
                            else if let container = object as? [String: Any], let array = container["accounts"] as? [Any] { items += array }
                            else { items.append(object) }
                        }
                        text = String(decoding: try JSONSerialization.data(withJSONObject: items), as: UTF8.self)
                    } catch { message = "文件无法读取或 JSON 格式不正确，请检查后重试。" }
                }.disabled(busy)
                Button("清空") { text = "" }.disabled(busy); Spacer()
                Button("导入账号") { perform { _ = try await model.request("import", text: text); text = ""; close() } }.buttonStyle(.borderedProminent).disabled(busy || text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
            Text("导入后不会切换当前登录。").font(.caption).foregroundStyle(.secondary)
        }
    }
    private var exportView: some View {
        VStack(alignment: .leading, spacing: 14) {
            Picker("导出格式", selection: $format) { Text("Star Codex Switcher").tag("Star"); Text("auth.json").tag("AuthJson"); Text("sub2api").tag("Sub2api"); Text("CPA").tag("Cpa") }.onChange(of: format) { _, _ in loadExport() }.disabled(busy)
            Text("预览隐藏凭据；复制和下载会包含完整账号凭据。").font(.caption).foregroundStyle(.secondary)
            Toggle("显示完整凭据", isOn: $reveal)
            ScrollView { Text(reveal ? content : preview).font(.system(.caption, design: .monospaced)).frame(maxWidth: .infinity, alignment: .leading).textSelection(.enabled) }.frame(height: 230)
            HStack {
                Button("复制") { NSPasteboard.general.clearContents(); NSPasteboard.general.setString(content, forType: .string); message = "已复制完整账号数据。" }.disabled(content.isEmpty || busy)
                Button("下载 JSON") {
                    let save = NSSavePanel(); save.allowedContentTypes = [.json]; save.nameFieldStringValue = "star-codex-account.json"
                    guard save.runModal() == .OK, let url = save.url else { return }
                    do { try Data(content.utf8).write(to: url, options: .atomic); try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path); message = "已保存导出文件。" }
                    catch { message = "无法保存文件，请选择可写入的位置。" }
                }.buttonStyle(.borderedProminent).disabled(content.isEmpty || busy)
            }
        }
    }
    private func cards(at date: Date) -> [MacCredit] {
        (account?.usage?.resetCards ?? []).filter {
            $0.status == "available" && $0.resetType == "codexRateLimits" && (MacTime.date($0.expiresAt) ?? .distantFuture) > date
        }.sorted {
            let a = MacTime.date($0.expiresAt) ?? .distantFuture
            let b = MacTime.date($1.expiresAt) ?? .distantFuture
            return a == b ? $0.id < $1.id : a < b
        }
    }

    private func resetActions(_ credits: [MacCredit]) -> some View {
        let pending = account?.usage?.pendingCardId
        let valid = credits.contains { $0.id == selectedCard } && (pending == nil || selectedCard == pending)
        let title = pending != nil ? "按原请求重试" : selectedCard == credits.first?.id ? "使用最近到期重置" : "使用所选重置卡"
        return VStack(alignment: .leading, spacing: 12) {
            Text(pending != nil ? "上次重置待确认。继续将使用原卡和原请求编号，不会换卡。" :
                valid ? "将消耗所选的 1 张重置卡。完成后刷新额度与次数，不会切换当前登录。" : "所选卡不可用，请重新选择或刷新后重试。")
                .padding().background(.orange.opacity(0.15), in: RoundedRectangle(cornerRadius: 10))
            HStack {
                Spacer()
                Button("取消") { close() }.disabled(busy)
                Button {
                    guard let card = selectedCard, let id = selection else { return }
                    perform {
                        _ = try await model.request("resetQuota", account: id, text: card)
                        if let error = model.state.error { throw MacFailure(message: error) }
                        close()
                    }
                } label: {
                    HStack { if busy { ProgressView().controlSize(.small) }; Text(busy ? "重置中…" : title) }
                }.buttonStyle(.borderedProminent).disabled(busy || !valid || (account?.usage?.resetCreditsRemaining ?? 0) <= 0)
            }
        }
    }
    private var resetView: some View {
        TimelineView(.periodic(from: .now, by: 30)) { timeline in
            VStack(alignment: .leading, spacing: 14) {
                Text(account?.profile.email ?? account?.profile.displayName ?? "账号已删除").font(.headline)
                Text("可用重置次数：\(account?.usage?.resetCreditsRemaining ?? 0)").bold()
                let available = cards(at: timeline.date)
                ForEach(available) { credit in
                    Button { selectedCard = credit.id } label: {
                        HStack(alignment: .top) {
                        Image(systemName: selectedCard == credit.id ? "largecircle.fill.circle" : "circle").foregroundStyle(Color.accentColor)
                        Text("可用").foregroundStyle(.green); Spacer()
                        VStack(alignment: .leading) { Text("发放时间").foregroundStyle(.secondary); Text(MacTime.display(credit.grantedAt)) }
                        Spacer()
                        VStack(alignment: .leading) { Text("到期时间").foregroundStyle(.secondary); Text(MacTime.display(credit.expiresAt)); Text("（\(MacTime.remaining(credit.expiresAt, now: timeline.date))）") }.foregroundStyle(Color.expiry(credit.expiresAt, now: timeline.date, reset: true))
                        }.padding().background(.quaternary, in: RoundedRectangle(cornerRadius: 10))
                    }.buttonStyle(.plain).disabled(busy || (account?.usage?.pendingCardId != nil && account?.usage?.pendingCardId != credit.id))
                }
                ForEach(Array((selection.flatMap { model.presentation[$0]?.windows } ?? []).enumerated()), id: \.offset) { _, window in
                    HStack { Text("额度自动恢复：\(MacTime.window(window.seconds)) \(MacTime.display(window.resetsAt))"); Text("（\(MacTime.remaining(window.resetsAt, now: timeline.date))）").foregroundStyle(.green) }.font(.caption)
                }
                resetActions(available)
            }
        }
    }
    private var sortView: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("可在主页面直接拖拽账号卡片，也可以使用下方按钮。排序自动保存，当前使用账号仍置顶。").foregroundStyle(.secondary)
            ForEach(Array(model.accounts.enumerated()), id: \.element.id) { index, row in
                HStack { Text(row.profile.email ?? row.profile.displayName); Spacer(); Button { if index > 0 { model.move(row.id, before: model.accounts[index - 1].id) } } label: { Image(systemName: "arrow.up") }.disabled(index == 0); Button { if index + 1 < model.accounts.count { model.move(model.accounts[index + 1].id, before: row.id) } } label: { Image(systemName: "arrow.down") }.disabled(index + 1 == model.accounts.count) }.padding(10)
            }
        }
    }
    private var settingsView: some View {
        VStack(alignment: .leading, spacing: 20) {
            Picker("外观", selection: $model.theme) { Text("跟随系统").tag("system"); Text("浅色").tag("light"); Text("深色").tag("dark") }.onChange(of: model.theme) { _, _ in model.saveAppearance() }
            Picker("主题色", selection: $model.accent) { Text("紫色").tag("purple"); Text("蓝色").tag("blue"); Text("青色").tag("teal"); Text("橙色").tag("orange") }.onChange(of: model.accent) { _, _ in model.saveAppearance() }
            Divider()
            Text("Codex 桌面应用").font(.headline)
            Text(UserDefaults.standard.string(forKey: "codexApplicationPath") ?? "自动查找系统或当前用户的 Applications 目录").font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
            HStack {
                Button("选择应用…") {
                    let picker = NSOpenPanel(); picker.allowedContentTypes = [.applicationBundle]; picker.allowsMultipleSelection = false
                    guard picker.runModal() == .OK, let url = picker.url else { return }
                    guard MacDesktop.valid(url) else { message = "请选择包含 Codex 桌面入口的官方应用，不能选择命令行程序。"; return }
                    UserDefaults.standard.set(url.path, forKey: "codexApplicationPath"); message = "已保存桌面应用位置。"
                }
                Button("自动查找") { UserDefaults.standard.removeObject(forKey: "codexApplicationPath"); message = "已恢复自动查找桌面应用。" }
            }.disabled(model.foreground)
            Divider()
            Text("额度定时刷新").font(.headline)
            HStack {
                Picker("刷新间隔", selection: $interval) { Text("禁用").tag(0); ForEach([2, 5, 10, 15], id: \.self) { Text("\($0) 分钟").tag($0) }; Text("自定义").tag(-1) }
                if interval == -1 { TextField("整数", text: $custom).frame(width: 65); Text("分钟") }
                Button("保存") { saveInterval() }.disabled(busy)
            }.onSubmit(saveInterval)
            Text("自定义范围 1–1440 分钟。后台静默刷新；禁用不影响手动刷新和到期前自动使用重置卡。应用驻留菜单栏时仍可刷新，电脑需保持唤醒。").font(.caption).foregroundStyle(.secondary)
            Toggle("切号或重启时自动修复项目和会话显示", isOn: Binding(get: { model.state.settings.automaticSessionRepair }, set: { model.run("automaticSessionRepair", value: $0) })).disabled(model.foreground)
            Toggle("实时检测 Codex 任务", isOn: Binding(get: { model.state.settings.liveTaskDetection }, set: { model.run("liveTaskDetection", value: $0) })).disabled(model.foreground)
            Text("更改后请通过本工具重启 Codex。开启会打开仅本机可访问的调试端口。运行中切号会倒计时 8 秒，可等待或取消。").font(.caption).foregroundStyle(.secondary)
            if model.state.settings.liveTaskDetection {
                Toggle("切号后自动续跑", isOn: Binding(get: { model.state.settings.resumeInterruptedTasks }, set: { model.run("resumeInterruptedTasks", value: $0) })).disabled(model.foreground)
                Text("使用新账号，仅向本次切号中断的主会话发送一次继续指令。跳过已结束、等待审批或输入的任务。").font(.caption).foregroundStyle(.secondary)
                Group {
                    Toggle("低额度时自动切号", isOn: Binding(get: { model.state.settings.autoSwitchLowQuota }, set: { model.run("autoSwitchLowQuota", value: $0) })).disabled(model.foreground)
                    Text("刷新全部账号后，任一额度达到阈值时，选择各项均高于各自阈值的账号。仅在 Codex 已连接时生效。").font(.caption).foregroundStyle(.secondary)
                    if model.state.settings.autoSwitchLowQuota { MacSwitchRules(model: model) }
                }
                if let id = model.state.activeAccountID, model.state.activeIdentityConfirmed {
                    MacQuotaRecovery(model: model, account: id).id(id)
                }
            }
            Toggle("到期前自动使用重置卡", isOn: Binding(get: { model.state.settings.autoResetEnabled }, set: { model.run("autoReset", value: $0) })).disabled(model.foreground)
            Toggle("菜单栏显示剩余百分比", isOn: Binding(get: { model.state.settings.showsMenuBarPercentage }, set: { model.run("percentage", value: $0) }))
            Picker("菜单栏显示额度", selection: Binding(get: { model.state.settings.statusBarUsageWindow }, set: { model.run("statusBarUsageWindow", text: $0) })) { Text("5 小时").tag("fiveHour"); Text("7 天").tag("weekly") }
            Toggle("登录时启动", isOn: $launchAtLogin).onChange(of: launchAtLogin) { _, enabled in
                do { if enabled { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }; if SMAppService.mainApp.status == .requiresApproval { SMAppService.openSystemSettingsLoginItems() } }
                catch { message = "无法修改登录项，请在系统设置的登录项中确认。"; launchAtLogin = SMAppService.mainApp.status == .enabled }
            }
            Divider(); MacUpdateSettings(updater: model.updater)
        }
    }
    private func perform(_ operation: @escaping @MainActor () async throws -> Void) {
        guard !busy else { return }; busy = true; message = ""
        Task { defer { busy = false }; do { try await operation() } catch { message = error.localizedDescription } }
    }
    private func saveInterval() {
        let minutes: Int
        if interval == -1 { guard custom.allSatisfy({ $0.isASCII && $0.isNumber }), let value = Int(custom), (1...1440).contains(value) else { message = "请输入 1–1440 的整数分钟。"; return }; minutes = value } else { minutes = interval }
        perform {
            _ = try await model.request("quotaRefreshInterval", text: String(minutes))
            guard model.state.settings.quotaRefreshIntervalMinutes == minutes else { throw MacFailure(message: model.state.error ?? "账号服务尚未确认刷新间隔，设置未保存，请重试。") }
            message = "已保存刷新间隔。"
        }
    }
    private func loadExport() { content = ""; preview = ""; perform { let value = try await model.request("export", account: selection, format: format); content = value.content ?? ""; preview = value.preview ?? "" } }
}

private struct MacSwitchRules: View {
    @ObservedObject var model: MacModel
    @State private var policy = MacSwitchPolicy()
    @State private var order = Array(repeating: "", count: 4)
    @State private var plans = ""
    @State private var feedback = ""
    @State private var busy = false
    var body: some View {
        DisclosureGroup("自动切号规则") {
            VStack(alignment: .leading, spacing: 10) {
                Toggle("有任务运行时也允许自动切号", isOn: $policy.whileRunning)
                Text("默认仅在空闲时切换。开启后倒计时 8 秒，可取消或等待。未开启自动续跑时，任务可能中断。").font(.caption).foregroundStyle(.secondary)
                Toggle("仅限勾选的账号", isOn: Binding(get: { policy.accountIds != nil }, set: { policy.accountIds = $0 ? [] : nil }))
                if policy.accountIds != nil {
                    Text("仅在所选账号之间自动切换，至少选择两个。").font(.caption).foregroundStyle(.secondary)
                    ForEach(model.state.accounts) { row in
                        Toggle(row.profile.email ?? row.profile.displayName, isOn: Binding(get: {
                            policy.accountIds?.contains(row.id) == true
                        }, set: { on in
                            policy.accountIds?.removeAll { $0 == row.id }
                            if on { policy.accountIds?.append(row.id) }
                        })).padding(.leading, 12)
                    }
                }
                Text("全局阈值").bold()
                limits($policy.short, $policy.week)
                Text("独立阈值").bold()
                ForEach(model.state.accounts) { row in
                    Toggle(row.profile.email ?? row.profile.displayName, isOn: Binding(get: {
                        policy.overrides.contains { $0.id == row.id }
                    }, set: { on in
                        policy.overrides.removeAll { $0.id == row.id }
                        if on { policy.overrides.append(MacAccountLimit(id: row.id, short: policy.short, week: policy.week)) }
                    }))
                    if policy.overrides.contains(where: { $0.id == row.id }) {
                        limits(limit(row.id, \.short), limit(row.id, \.week))
                    }
                }
                Text("未勾选的账号跟随全局。优先级全部留空时，优先选高出阈值最多的账号。").font(.caption).foregroundStyle(.secondary)
                ForEach(0..<4, id: \.self) { i in
                    Picker("第 \(i+1) 优先级", selection: $order[i]) {
                        Text("不指定").tag(""); Text("套餐").tag("plan"); Text("最早到期").tag("expiry")
                        Text("剩余额度").tag("remaining"); Text("重置卡").tag("credit")
                    }
                }
                Picker("重置卡偏好", selection: $policy.withoutCreditFirst) {
                    Text("有可用重置卡优先").tag(false); Text("无可用重置卡优先").tag(true)
                }
                TextField("套餐顺序，用逗号分隔", text: $plans)
                Text("可选 pro、plus、go、team、business、enterprise、edu、free。未列出的排最后。").font(.caption).foregroundStyle(.secondary)
                HStack { Button("保存规则") { save() }; Text(feedback).font(.caption) }
            }.padding(.vertical, 8).disabled(busy || model.foreground)
        }.onAppear {
            policy = model.state.settings.switchPolicy
            order = Array((policy.rules + Array(repeating: "", count: 4)).prefix(4))
            plans = policy.plans.joined(separator: ", ")
        }
    }

    private func limits(_ short: Binding<Int>, _ week: Binding<Int>) -> some View {
        HStack {
            Stepper("短周期 \(short.wrappedValue)%", value: short, in: 0...100)
            Stepper("每周 \(week.wrappedValue)%", value: week, in: 0...100)
        }
    }
    private func limit(_ id: UUID, _ key: WritableKeyPath<MacAccountLimit, Int>) -> Binding<Int> {
        Binding(get: { policy.overrides.first(where: { $0.id == id })?[keyPath: key] ?? 0 }, set: { value in
            if let i = policy.overrides.firstIndex(where: { $0.id == id }) { policy.overrides[i][keyPath: key] = value }
        })
    }
    private func save() {
        if let ids = policy.accountIds, ids.count < 2 { feedback = "请至少勾选两个参与自动切号的账号。"; return }
        policy.rules = order.filter { !$0.isEmpty }
        policy.plans = plans.lowercased().split(whereSeparator: { $0 == "," || $0 == "，" || $0.isWhitespace }).map(String.init)
        guard Set(policy.rules).count == policy.rules.count, Set(policy.plans).count == policy.plans.count,
              !policy.plans.isEmpty, Set(policy.plans).isSubset(of: Set(MacSwitchPolicy().plans)) else {
            feedback = "请检查套餐名和重复的优先条件。"; return
        }
        busy = true
        Task {
            defer { busy = false }
            do {
                let data = try JSONEncoder().encode(policy)
                _ = try await model.request("switchPolicy", text: String(decoding: data, as: UTF8.self))
                feedback = "已保存规则。"
            } catch { feedback = error.localizedDescription }
        }
    }
}

private struct MacQuotaRecovery: View {
    @ObservedObject var model: MacModel
    let account: UUID
    @State private var thread = ""
    @State private var prompt = "请继续刚才因额度用尽而暂停的任务，先核对已有进度，避免重复执行已完成的操作。"
    @State private var feedback = ""
    @State private var busy = false
    var body: some View {
        DisclosureGroup("原账号额度恢复后续跑") {
            VStack(alignment: .leading, spacing: 10) {
                Text("每个账号指定一个主会话。仅对开启后观察到、且因额度耗尽而失败的任务发送一次指令。").font(.caption)
                Button("读取正在运行的主会话") { run("liveThreads") }
                ForEach(model.state.settings.liveThreads, id: \.self) { id in
                    Button(id.uuidString) { thread = id.uuidString }.font(.caption.monospaced())
                }
                TextField("会话 ID 或链接", text: $thread)
                TextField("继续指令", text: $prompt, axis: .vertical).lineLimit(2...5)
                if let watch = model.state.settings.recovery {
                    Text(watch.status).foregroundStyle(.secondary)
                    Button("关闭续跑") { run("quotaRecovery") }
                }
                Button("保存并开启") {
                    guard let raw = thread.trimmingCharacters(in: .whitespacesAndNewlines).split(separator: "/").last,
                          let id = UUID(uuidString: String(raw)), !prompt.isEmpty, prompt.utf16.count <= 500,
                          let data = try? JSONEncoder().encode(["thread":id.uuidString, "prompt":prompt]) else {
                        feedback = "请填写有效的会话 ID 和 1–500 字的继续指令。"; return
                    }
                    run("quotaRecovery", text: String(decoding: data, as: UTF8.self))
                }
                Text(feedback).font(.caption)
            }.padding(.vertical, 8).disabled(model.foreground || busy)
        }.onAppear {
            if let watch = model.state.settings.recovery { thread = watch.thread.uuidString; prompt = watch.prompt }
        }
    }
    private func run(_ command: String, text: String? = nil) {
        busy = true
        Task {
            defer { busy = false }
            do {
                _ = try await model.request(command, account: account, text: text)
                feedback = command == "liveThreads" ? (model.state.settings.liveThreads.isEmpty ? "暂无运行中的主会话。" : "请选择会话。") : "设置已保存。"
            } catch { feedback = error.localizedDescription }
        }
    }
}

private struct MacUpdateSettings: View {
    @ObservedObject var updater: MacUpdater
    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack { Text("Star Codex Switcher \(updater.currentVersion)").font(.headline); Spacer(); Button("检查更新") { updater.checkForUpdates() }.disabled(updater.accountOperationInProgress || updater.isInstalling) }
            if let version = updater.availableVersion { Text("发现新版本 \(version)").foregroundStyle(.green) }
            if let error = updater.lastError { Text(error).foregroundStyle(.orange).font(.caption) }
            Toggle("自动检查更新", isOn: Binding(get: { updater.automaticallyChecks }, set: { updater.setAutomaticallyChecks($0) }))
            Text("仅使用当前芯片对应的更新包。").font(.caption).foregroundStyle(.secondary)
        }
    }
}
