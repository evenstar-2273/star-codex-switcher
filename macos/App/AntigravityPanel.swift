import AppKit
import SwiftUI
import UniformTypeIdentifiers

struct AgAccountPanel: View {
    @ObservedObject var model: MacModel
    let panel: AgPanel
    let masked: Bool
    let groups: [String]
    let tags: [String]
    let completed: () -> Void
    @Environment(\.dismiss) private var dismiss
    @State private var tab = 0
    @State private var keepWindows = true
    @State private var text = ""
    @State private var notePassword = ""
    @State private var passwordLocked = false
    @State private var passwordVisible = false
    @State private var busy = false
    @State private var failure: String?
    @State private var cancelling = false
    @State private var startedAt = Date.now

    private var first: AgAccount? { panel.accounts.first }
    private var title: String {
        switch panel.kind {
        case .add: "添加 Antigravity 账号"
        case .cli: "配置 Antigravity CLI"
        case .authorize: "重新授权"
        case .details: "账号详情"
        case .note: "账号备注"
        case .tags: "编辑标签"
        case .group: "移动到分组"
        case .export: "导出账号"
        case .switchAccount: first?.current == true ? "重启 Antigravity" : "切换账号"
        case .delete: "移入回收站"
        case .restore: "恢复账号"
        case .purge: "永久删除账号"
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            HStack {
                Text(title).font(.title2.bold())
                Spacer()
                if busy { ProgressView().controlSize(.small) }
                if busy, let operation = model.agOperation, ["authorize", "authorizeSwitch", "import", "local", "installCli"].contains(operation) {
                    let label = operation.hasPrefix("authorize") ? "取消授权" : operation == "installCli" ? "取消安装" : "取消操作"
                    Button(cancelling ? "正在取消…" : label) { cancel() }.keyboardShortcut(.cancelAction).disabled(cancelling)
                } else {
                    Button("关闭") { dismiss() }.keyboardShortcut(.cancelAction).disabled(busy)
                }
            }
            if let first, panel.kind != .note {
                Text(panel.accounts.count > 1 ? "已选择 \(panel.accounts.count) 个账号" : first.address(masked: masked))
                    .foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            }
            Divider()
            content.disabled(busy)
            loginStatus
            if let failure {
                Label(failure, systemImage: "exclamationmark.circle").foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }.padding(24).frame(width: panel.kind == .note ? 440 : 510).interactiveDismissDisabled(busy)
            .onAppear {
                if panel.ids.count == 1, let first {
                    switch panel.kind {
                    case .note:
                        text = first.note
                        do { notePassword = try AgNoteVault().open(first.sealedNotePassword, id: first.id) }
                        catch {
                            passwordLocked = true
                            failure = "本机无法解锁原密码。仍可修改备注，原密码会保留。"
                        }
                    case .group: text = first.group
                    case .tags: text = first.tags.joined(separator: "，")
                    default: break
                    }
                }
            }
            .onChange(of: tab) { _, _ in failure = nil }
            .onReceive(NotificationCenter.default.publisher(for: NSApplication.didResignActiveNotification)) { _ in
                passwordVisible = false
            }
            .onDisappear {
                notePassword = ""
                if busy && !cancelling && model.agOperation?.hasPrefix("authorize") == true { cancel() }
            }
    }

    @ViewBuilder private var loginStatus: some View {
        if panel.kind == .add || panel.kind == .authorize || panel.kind == .switchAccount {
            if busy, let progress = model.agProgress {
                TimelineView(.periodic(from: startedAt, by: 1)) { tick in
                    let elapsed = max(0, Int(tick.date.timeIntervalSince(startedAt)))
                    HStack {
                        Text(cancelling ? "正在取消…" : progress).fixedSize(horizontal: false, vertical: true)
                        Spacer()
                        Text("已用 \(elapsed) 秒").font(.caption).monospacedDigit().foregroundStyle(.secondary)
                    }.padding(10).background(.blue.opacity(0.09), in: RoundedRectangle(cornerRadius: 9))
                }
            }
        }
    }

    @ViewBuilder private var content: some View {
        switch panel.kind {
        case .add:
            Picker("添加方式", selection: $tab) {
                Text("浏览器授权").tag(0)
                Text("获取本地账号").tag(1)
                Text("导入账号").tag(2)
            }.pickerStyle(.segmented).labelsHidden()
            switch tab {
            case 0: authorization
            case 1:
                Text("从已登录的 Antigravity 桌面版读取当前账号，不会切换登录。")
                primary("获取本地账号", action: "local")
            default: importView
            }
        case .authorize: authorization
        case .cli: cli
        case .details:
            if let row = first { details(row) }
        case .group, .tags, .note: editor
        case .export:
            Label("导出文件和剪贴板会包含完整登录凭据，请妥善保管，勿分享给他人。", systemImage: "lock.shield").foregroundStyle(.orange)
            HStack {
                Spacer()
                Button("复制") { export(copy: true) }
                Button("下载 JSON") { export(copy: false) }.buttonStyle(.borderedProminent)
            }
        case .switchAccount:
            if let account = model.agAccounts.first(where: { $0.id == first?.id && !$0.deleted }) {
                if account.requiresVerification == true {
                    Text("请完成网页验证并刷新额度后再切换。")
                } else {
                    if !account.current { Toggle("保留窗口切换", isOn: $keepWindows) }
                    let keep = !account.current && keepWindows
                    Text(keep ? "只重载后台服务。若桌面版未运行，将自动启动。" : "将退出并重新打开 Antigravity，请先保存工作。")
                    if account.needsAuth { Text("请在 Google 授权页选择同一邮箱，授权成功后将自动继续切换。") }
                    primary(account.needsAuth ? "重新授权并继续" : (account.current ? "确认重启" : "确认切换"),
                            action: account.needsAuth ? "authorizeSwitch" : "switch", payload: keep ? "keep" : nil)
                }
            }
        case .delete:
            Text("所选账号和保存的凭据会移入本地回收站，可随时恢复。此操作不会退出桌面版登录。")
            primary("移入回收站", action: "delete", destructive: true)
        case .restore:
            Text("将所选账号放回账号总览，不会切换桌面版登录。")
            primary("恢复", action: "restore")
        case .purge:
            Text("将从本工具中永久删除所选账号及保存的凭据。此操作无法撤销。")
            primary("永久删除", action: "purge", destructive: true)
        }
    }

    @ViewBuilder private var authorization: some View {
        Text(panel.kind == .authorize
            ? "请在 Google 授权页选择上方账号，以更新该账号的登录凭据。"
            : "将在默认浏览器中打开 Google 授权页。授权已有账号会更新登录凭据，不会切换桌面版登录。")
        if busy {
            if !cancelling { Text("浏览器打开后，请在 10 分钟内完成授权。").font(.caption).foregroundStyle(.secondary) }
        } else {
            Text("授权结果会自动回传到本机，无需额外配置。").font(.caption).foregroundStyle(.secondary)
            primary("打开浏览器授权", action: "authorize")
        }
    }

    private var cli: some View {
        VStack(alignment: .leading, spacing: 12) {
            if model.agCliGuide.available {
                Text("已找到 agy。如果版本过低，可安装并改用本工具目录中的官方版本。")
            }
            AgInstallPrompt(installing: model.agOperation == "installCli", progress: model.agProgress) {
                perform {
                    try await model.agRequest("installCli")
                    guard model.agCliGuide.available else { failure = "未找到安装的 agy，请重新检测或指定路径。"; return }
                    completed()
                }
            }.padding(12).background(.blue.opacity(0.10), in: RoundedRectangle(cornerRadius: 10))
            Text("仅选择从官方渠道安装的 agy 可执行文件。").foregroundStyle(.secondary)
            HStack {
                Link("官方安装指引", destination: URL(string: "https://antigravity.google/docs/getting-started/?tab=cli")!)
                Spacer()
                Button("自动检测") { configure("") }
                Button("选择 agy…") {
                    let picker = NSOpenPanel()
                    picker.showsHiddenFiles = true
                    picker.canChooseDirectories = false
                    picker.prompt = "选择 agy"
                    guard picker.runModal() == .OK, let path = picker.url?.path else { return }
                    configure(path)
                }
            }
        }
    }

    private func configure(_ path: String) {
        perform {
            try await model.agRequest("cli", text: path)
            guard model.agCliGuide.available else { failure = "未找到 agy，请检查安装位置。"; return }
            completed()
        }
    }

    private var importView: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("粘贴账号 JSON、刷新令牌或邮箱，也可以从文件导入。仅导入邮箱的账号需要重新授权。")
            TextEditor(text: $text).font(.system(.body, design: .monospaced))
                .frame(height: 158).border(.secondary.opacity(0.25))
            HStack {
                Button("选择文件…") {
                    let picker = NSOpenPanel()
                    picker.allowedContentTypes = [.json, .plainText]
                    guard picker.runModal() == .OK, let url = picker.url else { return }
                    do {
                        let file = try FileHandle(forReadingFrom: url)
                        defer { try? file.close() }
                        guard let data = try file.read(upToCount: 4 * 1024 * 1024 + 1), data.count <= 4 * 1024 * 1024,
                              let value = String(data: data, encoding: .utf8)
                        else { failure = "文件过大或编码无效，请使用不超过 4 MB 的 UTF-8 文件。"; return }
                        text = value; failure = nil
                    } catch { failure = "文件无法读取，请检查后重试。" }
                }
                Button("清空") { text = "" }
                Spacer()
                Button("导入账号") {
                    perform {
                        try await model.agRequest("import", text: text)
                        text = ""; completed()
                    }
                }.buttonStyle(.borderedProminent).disabled(text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
    }

    private func details(_ row: AgAccount) -> some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                if !masked && !row.name.isEmpty { LabeledContent("名称", value: row.name) }
                LabeledContent("套餐", value: row.tier)
                LabeledContent("刷新时间", value: AgAccount.time(row.updatedAt))
                LabeledContent("切换时间", value: AgAccount.time(row.lastUsed))
                if !masked {
                    LabeledContent("分组", value: row.group.isEmpty ? "未分组" : row.group)
                    LabeledContent("标签", value: row.tags.isEmpty ? "暂无" : row.tags.joined(separator: " · "))
                }
                if row.deleted { LabeledContent("删除时间", value: AgAccount.time(row.deletedAt)) }
                ForEach(Array(row.periods.enumerated()), id: \.offset) { _, value in
                    Divider()
                    LabeledContent("\(value.model) · \(value.label)", value: "\(value.percent)%")
                    LabeledContent("恢复时间", value: AgAccount.time(value.resetAt)).foregroundStyle(.secondary)
                }
            }.padding(.horizontal, 2)
        }.frame(height: 285)
    }

    @ViewBuilder private var editor: some View {
        switch panel.kind {
        case .tags:
            Text("多个标签用逗号分隔，留空可清除所选账号的标签。")
            if panel.accounts.count > 1 { Text("保存后将替换所选账号的原有标签。").foregroundStyle(.orange) }
            TextField("输入标签", text: $text)
            if !tags.isEmpty {
                Menu("添加已有标签") {
                    ForEach(tags, id: \.self) { tag in
                        Button(tag) { if !parsedTags.contains(tag) { text = (parsedTags + [tag]).joined(separator: "，") } }
                    }
                }
            }
        case .group:
            Text("输入新分组名称或选择已有分组，留空移回未分组。")
            TextField("分组名称", text: $text)
            Menu("选择分组") {
                Button("未分组") { text = "" }
                ForEach(groups.filter { !$0.isEmpty }, id: \.self) { group in Button(group) { text = group } }
            }
        case .note:
            if let first { LabeledContent("账号", value: first.address(masked: masked)).lineLimit(1).truncationMode(.middle) }
            VStack(alignment: .leading, spacing: 6) {
                Text("密码").foregroundStyle(.secondary)
                HStack {
                    if passwordVisible { TextField("选填", text: $notePassword) }
                    else { SecureField("选填", text: $notePassword) }
                    Button { passwordVisible.toggle() } label: {
                        Image(systemName: passwordVisible ? "eye.slash" : "eye")
                    }.buttonStyle(.plain).accessibilityLabel(passwordVisible ? "隐藏密码" : "显示密码")
                }.disabled(passwordLocked)
            }
            VStack(alignment: .leading, spacing: 6) {
                Text("备注").foregroundStyle(.secondary)
                TextEditor(text: $text).font(.body).frame(height: 88).padding(6)
                    .scrollContentBackground(.hidden)
                    .background(Color(nsColor: .textBackgroundColor), in: RoundedRectangle(cornerRadius: 8))
                    .overlay(RoundedRectangle(cornerRadius: 8).stroke(Color.secondary.opacity(0.3)))
            }
        default: EmptyView()
        }
        HStack {
            Spacer()
            Button("保存") {
                perform {
                    var edit = AgEdit()
                    if panel.kind == .tags { edit.tags = parsedTags }
                    else if panel.kind == .group { edit.group = text }
                    else if let first, panel.kind == .note {
                        guard text.utf16.count <= 1000 else { throw MacFailure(message: "备注最多可填写 1000 个字符。") }
                        edit.note = text
                        if !passwordLocked {
                            edit.sealedNotePassword = try AgNoteVault().seal(notePassword, id: first.id)
                        }
                    }
                    try await model.agRequest("edit", ids: panel.ids, text: edit.json())
                    completed()
                }
            }.buttonStyle(.borderedProminent)
        }
    }

    private var parsedTags: [String] {
        text.components(separatedBy: CharacterSet(charactersIn: ",，\n"))
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
    }

    private func primary(_ label: String, action: String, destructive: Bool = false, payload: String? = nil) -> some View {
        HStack {
            Spacer()
            Button(label, role: destructive ? .destructive : nil) {
                perform { try await model.agRequest(action, ids: panel.ids, text: payload); completed() }
            }.buttonStyle(.borderedProminent)
        }
    }

    private func export(copy: Bool) {
        var destination: URL?
        if !copy {
            let save = NSSavePanel()
            save.allowedContentTypes = [.json]
            save.nameFieldStringValue = "antigravity-accounts.json"
            guard save.runModal() == .OK, let url = save.url else { return }
            destination = url
        }
        perform {
            guard let content = try await model.agRequest("export", ids: panel.ids), !content.isEmpty else {
                throw MacFailure(message: "没有可导出的凭据。")
            }
            if let destination {
                let manager = FileManager.default
                let file = destination.deletingLastPathComponent().appendingPathComponent(".ag-" + UUID().uuidString)
                guard manager.createFile(atPath: file.path, contents: nil, attributes: [.posixPermissions: 0o600]) else {
                    throw MacFailure(message: "无法保存，请选择可写的位置。")
                }
                defer { try? manager.removeItem(at: file) }
                try Data(content.utf8).write(to: file)
                if manager.fileExists(atPath: destination.path) {
                    _ = try manager.replaceItemAt(destination, withItemAt: file, options: .usingNewMetadataOnly)
                } else { try manager.moveItem(at: file, to: destination) }
                model.agMessage = "已保存导出文件。"
            } else {
                NSPasteboard.general.clearContents()
                guard NSPasteboard.general.setString(content, forType: .string) else { throw MacFailure(message: "无法写入剪贴板。") }
                model.agMessage = "已复制完整登录凭据，请妥善保管。"
            }
            completed()
        }
    }

    private func perform(_ operation: @escaping @MainActor () async throws -> Void) {
        guard !busy else { return }
        startedAt = .now
        busy = true; failure = nil
        Task {
            defer { busy = false; cancelling = false }
            do { try await operation() }
            catch let error as MacFailure {
                if cancelling && error.message == "已取消操作。" {
                    if panel.kind == .authorize || (panel.kind == .add && tab == 0) { model.agMessage = "已取消授权。" }
                    else if panel.kind == .cli { model.agMessage = "已取消安装。" }
                    else { model.agMessage = "已停止操作，已保存的账号仍会保留。" }
                    dismiss()
                } else { failure = error.localizedDescription }
            }
            catch { failure = "操作失败，请检查文件权限后重试。" }
        }
    }

    private func cancel() {
        cancelling = true
        Task {
            do { try await model.agRequest("cancel") }
            catch { cancelling = false; failure = error.localizedDescription }
        }
    }
}
