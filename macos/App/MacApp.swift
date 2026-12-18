import AppKit
import SwiftUI

@MainActor
final class MacDelegate: NSObject, NSApplicationDelegate {
    weak var model: MacModel?
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard model?.foreground != true else {
            let alert = NSAlert()
            alert.messageText = "账号操作尚未完成"
            alert.informativeText = model?.agOperation == "installCli"
                ? "请等待 Antigravity CLI 安装完成，或先取消安装。"
                : "请等待切换、重置或授权完成，也可以先取消添加账号。"
            alert.runModal()
            return .terminateCancel
        }
        model?.stop(); return .terminateNow
    }
}

@main
@MainActor
struct StarMacApp: App {
    @NSApplicationDelegateAdaptor(MacDelegate.self) private var delegate
    @StateObject private var model = MacModel()
    var body: some Scene {
        Window("Star Codex Switcher", id: "accounts") {
            MacMainView(model: model).frame(minWidth: 680, minHeight: 520)
                .tint(Color.accent(model.accent))
                .preferredColorScheme(model.theme == "dark" ? .dark : model.theme == "light" ? .light : nil)
                .onAppear { delegate.model = model; model.start() }
        }.defaultSize(width: 1060, height: 740)
        MenuBarExtra { MacTray(model: model) } label: {
            HStack { Image(systemName: "arrow.triangle.2.circlepath"); if model.state.settings.showsMenuBarPercentage, let percent = model.trayPercent { Text("\(percent)%").monospacedDigit() } }
        }
    }
}

private struct MacTray: View {
    @ObservedObject var model: MacModel
    @Environment(\.openWindow) private var openWindow
    var body: some View {
        Button("打开 Star Codex Switcher") { openWindow(id: "accounts"); NSApp.activate(ignoringOtherApps: true) }
        Divider()
        ForEach(model.accounts) { account in
            Button((account.id == model.state.activeAccountID ? "✓ " : "") + (account.profile.email ?? account.profile.displayName)) {
                openWindow(id: "accounts"); NSApp.activate(ignoringOtherApps: true)
                model.switching = account.id
            }.disabled(model.foreground || model.presentation[account.id]?.authenticationFailed == true)
        }
        Divider()
        Button("刷新额度") { model.refresh() }.disabled(!model.ready || model.refreshAll)
        Button("退出") { NSApp.terminate(nil) }.keyboardShortcut("q")
    }
}

extension Color {
    init(hex: String) { let value = UInt64(hex.trimmingCharacters(in: CharacterSet(charactersIn: "#")), radix: 16) ?? 0; self.init(red: Double((value >> 16) & 255) / 255, green: Double((value >> 8) & 255) / 255, blue: Double(value & 255) / 255) }
    static func accent(_ value: String) -> Color { switch value { case "blue": .blue; case "teal": .teal; case "orange": .orange; default: .purple } }
    static func expiry(_ value: String?, now: Date, reset: Bool = false) -> Color {
        guard let date = MacTime.date(value) else { return .secondary }; let remaining = date.timeIntervalSince(now)
        return remaining <= (reset ? 86400 : 259200) ? .red : remaining <= (reset ? 259200 : 604800) ? .orange : .green
    }
}
