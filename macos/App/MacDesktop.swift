import AppKit
import Foundation
import Darwin

struct MacFailure: LocalizedError { let message: String; var errorDescription: String? { message } }

@MainActor
enum MacDesktop {
    private struct Entry: Sendable { let pid: Int32; let parent: Int32; let started: String; let command: String }
    private static var closedApplication: URL?
    static func valid(_ url: URL) -> Bool {
        guard url.pathExtension == "app", let bundle = Bundle(url: url), let id = bundle.bundleIdentifier,
              let executable = bundle.executableURL, FileManager.default.isExecutableFile(atPath: executable.path) else { return false }
        if id == "com.openai.codex" { return true }
        return id.hasPrefix("com.openai.") && MacProcessIdentity.bundledExecutables(url.path).contains { FileManager.default.isExecutableFile(atPath: $0) }
    }
    private static var running: [NSRunningApplication] { NSWorkspace.shared.runningApplications.filter { $0.bundleURL.map(valid) == true } }
    private static func targets() throws -> [NSRunningApplication] {
        let home = try MacProcessIdentity.resolvedHome(ProcessInfo.processInfo.environment["CODEX_HOME"])
        return try running.filter { app in
            if app.isTerminated { return false }
            return try MacProcessIdentity.resolvedHome(MacProcessIdentity.home(pid: app.processIdentifier)) == home
        }
    }
    private static func installed() throws -> URL {
        let configured = UserDefaults.standard.string(forKey: "codexApplicationPath").map { URL(fileURLWithPath: $0) }
        let userApplications = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Applications")
        let candidates = [configured, closedApplication, NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.openai.codex"),
            URL(fileURLWithPath: "/Applications/Codex.app"), URL(fileURLWithPath: "/Applications/ChatGPT.app"),
            userApplications.appendingPathComponent("Codex.app"), userApplications.appendingPathComponent("ChatGPT.app")]
        guard let url = candidates.compactMap({ $0 }).first(where: valid) else { throw MacFailure(message: "找不到 Codex 桌面应用，请先安装。账号管理和浏览器授权仍可使用。") }
        return url
    }
    private static func snapshot() async throws -> [Entry] {
        try await Task.detached {
            let process = Process(); let pipe = Pipe()
            process.executableURL = URL(fileURLWithPath: "/bin/ps"); process.arguments = ["-axww", "-o", "pid=,ppid=,lstart=,command="]
            process.standardOutput = pipe; process.standardError = FileHandle.nullDevice
            try process.run(); let data = pipe.fileHandleForReading.readDataToEndOfFile(); process.waitUntilExit()
            guard process.terminationStatus == 0 else { throw MacFailure(message: "无法确认 Codex 后台进程，已停止切换。") }
            return String(decoding: data, as: UTF8.self).split(separator: "\n").compactMap { line -> Entry? in
                let parts = line.split(maxSplits: 7, omittingEmptySubsequences: true, whereSeparator: { $0.isWhitespace })
                guard parts.count == 8, let pid = Int32(parts[0]), let parent = Int32(parts[1]) else { return nil }
                return Entry(pid: pid, parent: parent, started: parts[2...6].joined(separator: " "), command: String(parts[7]))
            }
        }.value
    }
    static func close() async throws {
        let apps = try targets(); let roots = Set(apps.map(\.processIdentifier)); let paths = apps.compactMap(\.bundleURL).map(\.path)
        // Recovery closes once more before restoring credentials. If that call
        // finds no running UI, retain the custom location captured on first close.
        if let application = apps.first?.bundleURL { closedApplication = application }
        let before = try await snapshot(); var descendants = roots
        var changed = true
        while changed { changed = false; for row in before where descendants.contains(row.parent) && !descendants.contains(row.pid) { descendants.insert(row.pid); changed = true } }
        // Cockpit captures owned direct stdio app-servers before their UI parent exits.
        // Preserve independent CLI sessions even when they use the same executable.
        var servers: [Entry] = []
        for row in before where descendants.contains(row.pid) && !roots.contains(row.pid) {
            let candidates = paths.filter { bundle in MacProcessIdentity.bundledExecutables(bundle).contains { executable in
                row.command.hasPrefix(executable + " ") || row.command.hasPrefix("\"" + executable + "\" ")
            } }
            if candidates.isEmpty { continue }
            let identity = try MacProcessIdentity.inspect(pid: row.pid)
            if candidates.contains(where: { MacProcessIdentity.isDirectAppServer(identity, bundle: $0) }) { servers.append(row) }
        }
        for app in apps where !app.isTerminated { _ = app.terminate() }
        let deadline = Date().addingTimeInterval(30)
        while apps.contains(where: { !$0.isTerminated }) {
            guard Date() < deadline else { throw MacFailure(message: "Codex 尚未退出，请先结束正在运行的任务并关闭窗口。账号未切换。") }
            try await Task.sleep(for: .milliseconds(150))
        }
        var current = try await snapshot()
        for server in servers where current.contains(where: { $0.pid == server.pid && $0.started == server.started && $0.command == server.command }) {
            if kill(server.pid, SIGTERM) != 0 && errno != ESRCH { throw MacFailure(message: "无法关闭 Codex 的账号后台进程，请手动退出后重试。") }
        }
        while servers.contains(where: { old in current.contains(where: { $0.pid == old.pid && $0.started == old.started && $0.command == old.command }) }) {
            guard Date() < deadline else { throw MacFailure(message: "Codex 后台尚未退出，已停止写入账号。请关闭相关进程后重试。") }
            try await Task.sleep(for: .milliseconds(150)); current = try await snapshot()
        }
        try await Task.sleep(for: .milliseconds(150))
        guard try targets().isEmpty else { throw MacFailure(message: "Codex 在切换前重新启动，请关闭后重试。") }
    }
    static func inspect(port: Int) async throws -> String {
        let apps = try targets()
        guard !apps.isEmpty else { return "stopped" }
        guard (1024...65535).contains(port) else { return "unavailable" }
        let owners = try await Task.detached {
            let process = Process(), pipe = Pipe()
            process.executableURL = URL(fileURLWithPath: "/usr/sbin/lsof")
            process.arguments = ["-nP", "-a", "-iTCP@127.0.0.1:\(port)", "-sTCP:LISTEN", "-t"]
            process.standardOutput = pipe
            process.standardError = FileHandle.nullDevice
            try process.run()
            let output = pipe.fileHandleForReading.readDataToEndOfFile()
            process.waitUntilExit()
            return Set(String(decoding: output, as: UTF8.self).split(separator: "\n").compactMap { Int32($0) })
        }.value
        return owners.count == 1 && apps.contains(where: { !$0.isTerminated && owners.contains($0.processIdentifier) })
            ? "connected" : "unavailable"
    }
    static func open(port: Int = 0) async throws {
        let configuration = NSWorkspace.OpenConfiguration(); configuration.activates = true; configuration.createsNewApplicationInstance = true
        if (1024...65535).contains(port) {
            configuration.arguments = ["--remote-debugging-address=127.0.0.1", "--remote-debugging-port=\(port)"]
        }
        configuration.environment = ["CODEX_HOME": try MacProcessIdentity.resolvedHome(ProcessInfo.processInfo.environment["CODEX_HOME"])]
        let application = try installed()
        let launched: NSRunningApplication
        do { launched = try await NSWorkspace.shared.openApplication(at: application, configuration: configuration) }
        catch { throw MacFailure(message: "Codex 无法启动，请确认官方桌面应用安装完整后重试。") }
        let deadline = Date().addingTimeInterval(15)
        while !launched.isFinishedLaunching {
            guard Date() < deadline else { throw MacFailure(message: "Codex 启动超时，请检查安装后重试。") }
            try await Task.sleep(for: .milliseconds(150))
        }
        guard !launched.isTerminated else { throw MacFailure(message: "Codex 启动后退出，请检查安装后重试。") }
    }
}
