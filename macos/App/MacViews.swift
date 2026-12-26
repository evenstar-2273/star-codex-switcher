import AppKit
import SwiftUI
import UniformTypeIdentifiers

struct MacMainView: View {
    @ObservedObject var model: MacModel
    @State private var panel = ""
    @State private var selection: UUID?
    @State private var deleting: MacAccount?
    var body: some View {
        HStack(spacing: 18) {
            VStack(spacing: 10) {
                platformButton("Codex", antigravity: false)
                platformButton("Antigravity", antigravity: true)
            }.padding(7).background(.regularMaterial, in: Capsule())
                .overlay(Capsule().stroke(.secondary.opacity(0.18)))
                .disabled(model.agOperation == "installCli")
            VStack(spacing: 20) {
                MacUpdateNotice(updater: model.updater)
                if let error = model.error ?? (model.showAntigravity ? nil : model.state.error) {
                    HStack {
                        Image(systemName: "exclamationmark.triangle.fill")
                        Text(error).textSelection(.enabled)
                        Spacer()
                        Button { model.error = nil; model.run("dismissError") } label: { Image(systemName: "xmark") }
                    }.padding().background(.orange.opacity(0.15), in: RoundedRectangle(cornerRadius: 12)).foregroundStyle(.red)
                }
                if model.showAntigravity { AntigravityOverview(model: model) }
                else { codexAccounts }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
        }.padding(20).background(Color(nsColor: .windowBackgroundColor))
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            if model.ready && !model.foreground && !model.showAntigravity { model.run("refreshQuiet") }
        }
        .onChange(of: model.switching) { _, target in if target != nil { model.showAntigravity = false } }
        .modifier(CodexDialogs(model: model, panel: $panel, selection: $selection, deleting: $deleting))
    }
    private func platformButton(_ title: String, antigravity: Bool) -> some View {
        let selected = model.showAntigravity == antigravity
        return Button { model.showAntigravity = antigravity } label: {
            Group {
                if let url = Bundle.main.url(forResource: title.lowercased(), withExtension: "png"), let icon = NSImage(contentsOf: url) {
                    Image(nsImage: icon).resizable().scaledToFit()
                } else { Image(systemName: antigravity ? "sparkles" : "chevron.left.forwardslash.chevron.right").font(.title2) }
            }.frame(width: 25, height: 25)
                .padding(9).background(Color.white.opacity(selected ? 1 : 0.72), in: RoundedRectangle(cornerRadius: 15))
                .overlay(RoundedRectangle(cornerRadius: 15).stroke(selected ? Color.accent(model.accent) : .clear, lineWidth: 2))
                .opacity(selected ? 1 : 0.60)
        }.buttonStyle(.plain).help(title).accessibilityLabel(title)
            .accessibilityAddTraits(selected ? .isSelected : [])
    }
    private var codexAccounts: some View {
        VStack(spacing: 20) {
            HStack {
                Text("Codex").font(.largeTitle.bold()); Text("\(model.accounts.count) 个账号").foregroundStyle(.secondary)
                Button { panel = "sort" } label: { Image(systemName: "arrow.up.arrow.down") }.help("账号排序")
                Spacer()
                Button { selection = nil; panel = "add" } label: { Label("添加账号", systemImage: "plus") }.buttonStyle(.borderedProminent).disabled(!model.ready || model.foreground)
                Button { panel = "import" } label: { Label("导入", systemImage: "square.and.arrow.down") }.disabled(!model.ready || model.foreground)
                Button { model.refresh() } label: { HStack { if model.refreshAll { ProgressView().controlSize(.small) } else { Image(systemName: "arrow.clockwise") }; Text("刷新") } }.disabled(!model.ready || model.refreshAll)
                Button { panel = "settings" } label: { Label("设置", systemImage: "gearshape") }
            }
            if !model.ready { ProgressView("正在读取本地账号…").frame(maxWidth: .infinity, maxHeight: .infinity) }
            else if model.accounts.isEmpty { ContentUnavailableView("还没有账号", systemImage: "person.crop.circle.badge.plus", description: Text("点击添加账号，通过浏览器授权、获取本地账号或导入 JSON。")) }
            else {
                ScrollView { LazyVGrid(columns: [GridItem(.adaptive(minimum: 340), spacing: 16)], spacing: 16) {
                    ForEach(model.accounts) { row in
                        MacAccountCard(model: model, row: row, action: { action in
                            selection = row.id
                            if action == "delete" { deleting = row } else { panel = action }
                        })
                        .draggable(row.id.uuidString)
                        .dropDestination(for: String.self) { values, _ in
                            guard let value = values.first, let id = UUID(uuidString: value), model.accounts.contains(where: { $0.id == id }) else { return false }
                            model.move(id, before: row.id); return true
                        }
                    }
                }.padding(2) }
            }
        }
    }
}

private struct CodexDialogs: ViewModifier {
    @ObservedObject var model: MacModel
    @Binding var panel: String
    @Binding var selection: UUID?
    @Binding var deleting: MacAccount?
    func body(content: Content) -> some View {
        content
        .sheet(isPresented: Binding(get: { !panel.isEmpty }, set: { if !$0 { panel = "" } })) {
            MacPanel(model: model, panel: panel, selection: selection) { panel = "" }
        }
        .sheet(isPresented: Binding(get: { model.progress != nil }, set: { if !$0 && model.progress?.percent == 100 { model.progress = nil } })) {
            if let progress = model.progress { VStack(alignment: .leading, spacing: 22) {
                Text(progress.title).font(.title.bold())
                Text(progress.message)
                ProgressView(value: progress.seconds.map { Double($0) * 12.5 } ?? Double(progress.percent), total: 100)
                Text(model.state.settings.automaticSessionRepair ? "检查任务 → 验证账号 → 关闭 Codex → 恢复项目 → 修复会话 → 启动" : "检查任务 → 验证账号 → 关闭 Codex → 启动").font(.caption).foregroundStyle(.secondary)
                if progress.activity == "prompt" || progress.activity == "waiting" || progress.activity == "countdown" {
                    Text(progress.hint ?? "立即继续可能中断任务。等待期间可随时取消。").foregroundStyle(.orange)
                    HStack {
                        Button("取消") { model.run("switchCancel", text: progress.choiceId) }
                        Spacer()
                        Button("立即继续") { model.run("switchNow", text: progress.choiceId) }
                        if progress.activity != "waiting" {
                            Button(progress.disconnected == true ? "等待 Codex 退出" : "等待任务完成后继续") { model.run("switchWait", text: progress.choiceId) }.buttonStyle(.borderedProminent)
                        }
                    }
                }
                if progress.activity == "reauthorize", let id = UUID(uuidString: progress.choiceId ?? "") {
                    HStack {
                        Button("取消") { model.progress = nil }
                        Spacer()
                        Button("重新授权并继续切号") { model.run("authorizeSwitch", account:id) }
                            .buttonStyle(.borderedProminent).disabled(model.foreground)
                    }
                }
                if progress.activity == "authorizing" {
                    Button("取消授权") { model.run("cancelAdd") }
                }
                if let rows = progress.sessions, !rows.isEmpty {
                    MacResumeRows(model: model, rows: rows, complete: progress.percent == 100)
                }
                if let notice = progress.notice { Text(notice).foregroundStyle(.orange) }
                if progress.percent == 100 { HStack { Spacer(); Button("关闭") { model.progress = nil } } }
            }.padding(30).frame(width: 520).interactiveDismissDisabled(progress.percent < 100) }
        }
        .confirmationDialog("删除账号", isPresented: Binding(get: { deleting != nil }, set: { if !$0 { deleting = nil } }), titleVisibility: .visible) {
            Button("删除账号", role: .destructive) { if let row = deleting { model.run("remove", account: row.id) }; deleting = nil }
            Button("取消", role: .cancel) { deleting = nil }
        } message: { Text("从工具中移除此账号和保存的凭据，不会删除 Codex 的项目与对话，也不会退出当前 Codex 登录。") }
        .confirmationDialog(model.switching == model.state.activeAccountID ? "重启 Codex" : "切换账号", isPresented: Binding(get: { model.switching != nil }, set: { if !$0 { model.switching = nil } }), titleVisibility: .visible) {
            Button("继续") {
                if let id = model.switching { model.run(id == model.state.activeAccountID ? "restart" : "switch", account: id) }
                model.switching = nil
            }
            Button("取消", role: .cancel) { model.switching = nil }
        } message: { Text("将关闭并重新打开 Codex，保留本地项目与会话。请先等待正在运行的任务完成。") }
    }
}

private struct MacAccountCard: View {
    @ObservedObject var model: MacModel
    let row: MacAccount
    let action: (String) -> Void
    var active: Bool { row.id == model.state.activeAccountID }
    var presentation: MacPresentation? { model.presentation[row.id] }
    var body: some View {
        TimelineView(.periodic(from: .now, by: 30)) { timeline in
            VStack(alignment: .leading, spacing: 14) {
                HStack {
                    Text(row.initials).font(.title2.bold()).frame(width: 44, height: 44).background(.blue.opacity(0.13), in: RoundedRectangle(cornerRadius: 10))
                    VStack(alignment: .leading) { Text(row.profile.email ?? row.profile.displayName).font(.headline).lineLimit(1).help(row.profile.email ?? row.profile.displayName); if active { Text("当前使用").font(.caption.bold()).foregroundStyle(Color.accent(model.accent)) } }
                    Spacer(minLength: 3)
                    if let badge = presentation?.badge {
                        Text((badge.key.hasPrefix("pro") ? "◇ " : "") + badge.label).font(.caption.bold()).padding(.horizontal, 10).padding(.vertical, 5)
                            .foregroundStyle(Color(hex: badge.foreground)).background(Color(hex: badge.background), in: Capsule())
                            .overlay(Capsule().stroke(Color(hex: badge.border)))
                    }
                }
                ForEach(Array((presentation?.windows ?? []).enumerated()), id: \.offset) { _, window in
                    VStack(alignment: .leading, spacing: 5) {
                        HStack { Text(MacTime.window(window.seconds) + "剩余"); Spacer(); Text("\(window.remainingPercent)%").bold().foregroundStyle(tone(window.remainingPercent)) }
                        ProgressView(value: Double(window.remainingPercent), total: 100).tint(tone(window.remainingPercent))
                        if window.resetsAt != nil { Text("\(MacTime.display(window.resetsAt)) 恢复（\(MacTime.remaining(window.resetsAt, now: timeline.date))）").font(.caption.bold()) }
                    }
                }
                if presentation?.windows.isEmpty != false { Text("暂时无法获取额度").foregroundStyle(.secondary) }
                if let error = presentation?.error {
                    HStack(alignment: .top) { Image(systemName: "exclamationmark.circle"); VStack(alignment: .leading, spacing: 5) {
                        Text(error).font(.caption); if row.usage != nil { Text("显示上次额度，仅供参考").font(.caption2).foregroundStyle(.secondary) }
                    }; if presentation?.authenticationFailed == true { Button("重新授权") { action("add") }.controlSize(.small).disabled(model.foreground) } }
                        .padding(10).background((presentation?.authenticationFailed == true ? Color.red : Color.orange).opacity(0.12), in: RoundedRectangle(cornerRadius: 9))
                        .foregroundStyle(presentation?.authenticationFailed == true ? .red : .orange)
                }
                if let result = model.feedback[row.id] { Text(result).font(.caption).foregroundStyle(result.hasPrefix("刷新成功") ? .green : .orange) }
                Divider()
                if let subscription = row.subscription {
                    HStack(alignment: .top) { Image(systemName: "calendar"); Text("有效期：\(MacTime.display(subscription.activeUntil, full: true))"); Text(subscription.isVerified ? MacTime.remaining(subscription.activeUntil, now: timeline.date) : "待核验").foregroundStyle(subscription.isVerified ? Color.expiry(subscription.activeUntil, now: timeline.date) : .secondary) }.font(.caption)
                } else { Label(row.planType == "free" ? "免费账号，无付费订阅" : "有效期：待核验", systemImage: "calendar").font(.caption).foregroundStyle(.secondary) }
                Label(row.usage?.resetCreditsExpireAt == nil ? "重置卡：暂无到期信息" : "重置卡最早到期 \(MacTime.display(row.usage?.resetCreditsExpireAt))（\(MacTime.remaining(row.usage?.resetCreditsExpireAt, now: timeline.date))）", systemImage: "arrow.counterclockwise")
                    .font(.caption).foregroundStyle(Color.expiry(row.usage?.resetCreditsExpireAt, now: timeline.date, reset: true))
                Divider()
                HStack(spacing: 8) {
                    Button { model.switching = row.id } label: { Label(active ? "重启" : "切换", systemImage: active ? "arrow.counterclockwise" : "arrow.left.arrow.right") }.buttonStyle(.borderedProminent).disabled(model.foreground || presentation?.authenticationFailed == true)
                    Button("重置 \((row.usage?.resetCreditsRemaining).map { String($0) } ?? "未知") 次") { action("reset") }.disabled(model.foreground || (row.usage?.resetCreditsRemaining ?? 0) <= 0 || presentation?.authenticationFailed == true)
                    Spacer(minLength: 0)
                    Button { model.refresh(row.id) } label: { if model.refreshes.contains(row.id) || model.refreshAll { ProgressView().controlSize(.small) } else { Image(systemName: "arrow.clockwise") } }.disabled(model.refreshes.contains(row.id) || model.refreshAll).help("刷新此账号")
                    Button { action("export") } label: { Image(systemName: "square.and.arrow.up") }.disabled(model.foreground).help("导出")
                    Button { action("delete") } label: { Image(systemName: "trash") }.disabled(model.foreground).help("删除")
                }.controlSize(.small)
            }.padding(18).frame(maxWidth: .infinity, alignment: .leading)
                .background(active ? Color.accent(model.accent).opacity(0.10) : Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 16))
                .overlay(RoundedRectangle(cornerRadius: 16).stroke(active ? Color.accent(model.accent) : .secondary.opacity(0.22)))
        }
    }
    private func tone(_ percent: Int) -> Color { percent <= 20 ? .red : percent <= 50 ? .orange : .green }
}

private struct MacUpdateNotice: View {
    @ObservedObject var updater: MacUpdater
    var body: some View {
        if let version = updater.availableVersion {
            HStack { Label("发现新版本 \(version)", systemImage: "sparkles"); Spacer(); Button("查看更新") { updater.checkForUpdates() }.disabled(updater.accountOperationInProgress || updater.isInstalling) }
                .padding(12).background(.blue.opacity(0.12), in: RoundedRectangle(cornerRadius: 10))
        }
    }
}

private struct MacResumeRows: View {
    @ObservedObject var model: MacModel
    let rows: [MacResumeRow]
    let complete: Bool
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 8) {
                ForEach(rows) { row in
                    HStack {
                        Text(row.title).lineLimit(1).help(row.title)
                        Spacer()
                        Text(row.status).foregroundStyle(.secondary)
                        if row.canCancel {
                            Button("取消") { model.run("resumeCancel", text: row.id) }
                        } else if complete && row.canRetry {
                            Button("重试") { model.run("resumeRetry", text: row.id) }.disabled(model.foreground)
                        }
                    }.frame(minHeight: 30)
                }
            }
        }.frame(height: min(180, CGFloat(rows.count) * 38))
    }
}
