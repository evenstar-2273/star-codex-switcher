import AppKit
import SwiftUI

struct AgAccountCard: View {
    let row: AgAccount
    @Binding var selected: Bool
    let masked: Bool
    let compact: Bool
    let refreshing: Bool
    let refresh: () -> Void
    let show: (AgPanel.Kind) -> Void

    private var accent: Color {
        if row.tier.contains("ULTRA") { return .orange }
        if row.tier.contains("PRO") { return .blue }
        return .secondary
    }
    private var highlight: Bool { row.current || selected }

    var body: some View {
        VStack(alignment: .leading, spacing: compact ? 8 : 10) {
            HStack(spacing: 8) {
                Toggle("选择账号", isOn: $selected).labelsHidden().toggleStyle(.checkbox)
                Button { show(.details) } label: {
                    Text(row.address(masked: masked)).font(.headline).lineLimit(1).truncationMode(.middle)
                }.buttonStyle(.plain).help(row.address(masked: masked))
                Spacer(minLength: 0)
                if row.current {
                    Text("当前").font(.caption.bold()).padding(.horizontal, 7).padding(.vertical, 4)
                        .foregroundStyle(.green).background(.green.opacity(0.12), in: Capsule())
                }
                Text(row.tier).font(.caption.bold()).padding(.horizontal, 9).padding(.vertical, 4)
                    .foregroundStyle(accent).background(accent.opacity(0.15), in: Capsule())
            }
            HStack(spacing: 8) {
                Label(AgAccount.time(row.deleted ? row.deletedAt : row.updatedAt), systemImage: row.deleted ? "trash" : "clock")
                    .help(row.deleted ? "移入回收站的时间" : "上次刷新时间").lineLimit(1)
                if !row.deleted {
                    Spacer(minLength: 0)
                    Button { show(.note) } label: {
                        Label(row.hasNote ? "账号备注" : "加备注", systemImage: "doc.text")
                            .lineLimit(1).fixedSize().fontWeight(.semibold)
                            .foregroundStyle(row.hasNote ? Color.accentColor : Color.secondary)
                            .padding(.horizontal, 8).padding(.vertical, 4)
                            .background((row.hasNote ? Color.accentColor : Color.secondary).opacity(0.1), in: Capsule())
                            .overlay(Capsule().stroke((row.hasNote ? Color.accentColor : Color.secondary).opacity(0.35)))
                    }.buttonStyle(.plain)
                }
            }.font(.caption).foregroundStyle(.secondary)
            if !masked && (!row.group.isEmpty || !row.tags.isEmpty) {
                HStack(spacing: 6) {
                    if !row.group.isEmpty { Label(row.group, systemImage: "folder") }
                    if !row.tags.isEmpty { Text(row.tags.map { "#" + $0 }.joined(separator: "  ")).foregroundStyle(.secondary) }
                }.font(.caption).lineLimit(1)
            }
            if !row.deleted {
                if row.requiresVerification == true {
                    AgVerification(row: row, refreshing: refreshing, refresh: refresh)
                } else if !row.error.isEmpty || row.needsAuth {
                    HStack {
                        Text(row.error.isEmpty ? "登录已失效" : row.error).font(.caption).fixedSize(horizontal: false, vertical: true)
                        if row.needsAuth { Button("重新授权") { show(.authorize) }.fixedSize() }
                    }.padding(8).background(.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 8))
                }
                if row.periods.isEmpty {
                    Text("暂无配额数据").font(.caption).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity).padding(.vertical, compact ? 0 : 12)
                } else {
                    if row.quotaSummaryStale == true {
                        Text("刷新失败，以下为上次成功数据").font(.caption).foregroundStyle(.secondary)
                    }
                    TimelineView(.periodic(from: .now, by: 30)) { tick in
                        if compact {
                            ScrollView(.horizontal, showsIndicators: false) {
                                HStack(spacing: 18) {
                                    ForEach(Array(row.periods.enumerated()), id: \.offset) { _, value in
                                        HStack(spacing: 5) {
                                            Text("\(value.model) · \(value.label)")
                                            Text("\(value.percent)%").bold().foregroundStyle(tone(value.percent))
                                            Text(value.countdown(at: tick.date)).foregroundStyle(.secondary).help(AgAccount.time(value.resetAt))
                                        }.font(.caption)
                                    }
                                }
                            }
                        } else { AgQuotaGrid(row: row, now: tick.date) }
                    }
                }
            }
            VStack(spacing: compact ? 8 : 10) {
                Divider()
                actions
            }.frame(maxHeight: .infinity, alignment: .bottom)
        }
        .padding(.horizontal, compact ? 12 : 14)
        .padding(.top, compact ? 12 : 16)
        .padding(.bottom, 12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 16))
        .overlay(RoundedRectangle(cornerRadius: 16).stroke(highlight ? Color.blue : .secondary.opacity(0.2), lineWidth: highlight ? 1.5 : 1))
    }

    private var actions: some View {
        HStack(spacing: 5) {
            icon(.details, "账号详情", "info.circle")
            if row.deleted {
                Spacer()
                Button("恢复") { show(.restore) }
                Button("永久删除", role: .destructive) { show(.purge) }
            } else {
                icon(.tags, "编辑标签", "tag")
                icon(.group, "移动到分组", "folder")
                Spacer(minLength: 0)
                icon(.switchAccount, row.current ? "重启 Antigravity" : "切换账号", row.current ? "arrow.counterclockwise" : "play")
                    .disabled(!row.canSwitch || refreshing)
                Button(action: refresh) {
                    if refreshing { ProgressView().controlSize(.mini).frame(width: 16, height: 16) }
                    else { Image(systemName: "arrow.clockwise").frame(width: 16, height: 16) }
                }.disabled(refreshing).help("刷新额度")
                icon(.export, "导出账号", "square.and.arrow.up")
                icon(.delete, "移入回收站", "trash")
            }
        }.controlSize(.small)
    }

    private func icon(_ kind: AgPanel.Kind, _ label: String, _ symbol: String) -> some View {
        Button { show(kind) } label: { Image(systemName: symbol).frame(width: 16, height: 16) }
            .help(label).accessibilityLabel(label)
    }
}

private struct AgVerification: View {
    let row: AgAccount
    let refreshing: Bool
    let refresh: () -> Void
    @State private var copied = false
    @State private var explainVerification = false

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Label("需网页验证", systemImage: "exclamationmark.shield").bold().foregroundStyle(.orange)
            if let url = row.verificationLink {
                HStack {
                    Link("网页验证", destination: url)
                    Button(copied ? "已复制" : "复制验证链接") {
                        NSPasteboard.general.clearContents()
                        copied = NSPasteboard.general.setString(url.absoluteString, forType: .string)
                    }
                }
            } else {
                Button("网页验证") { explainVerification = true }
                    .alert("需网页验证", isPresented: $explainVerification) {
                        Button("知道了", role: .cancel) {}
                    } message: {
                        Text("Google 暂未提供验证链接。请在 Antigravity 中登录这个账号并按提示完成验证，再回来刷新额度。")
                    }
            }
            Button(refreshing ? "刷新中…" : "已完成验证，刷新账号", action: refresh).disabled(refreshing)
        }.font(.caption).padding(8).frame(maxWidth: .infinity, alignment: .leading)
            .background(.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 8))
    }
}

private func tone(_ percent: Int) -> Color {
    percent <= 20 ? .red : percent <= 50 ? .orange : .green
}

struct AgQuotaGrid: View {
    let row: AgAccount
    let now: Date

    var body: some View {
        ForEach(row.models, id: \.self) { name in
            Divider()
            HStack(alignment: .center, spacing: 12) {
                VStack(spacing: 4) {
                    if name.lowercased().contains("gemini") {
                        Image(systemName: "sparkle").foregroundStyle(LinearGradient(colors: [.blue, .purple, .pink], startPoint: .bottomLeading, endPoint: .topTrailing))
                    } else if name.lowercased().contains("claude") {
                        Image(systemName: "sun.max.fill").foregroundStyle(.orange)
                    } else { Image(systemName: "sparkles").foregroundStyle(.blue) }
                    Text(name).font(.caption.bold()).multilineTextAlignment(.center).lineLimit(2).help(name)
                }.frame(width: 66)
                let quotas = row.periods.filter { $0.model == name }
                ForEach(Array(quotas.enumerated()), id: \.offset) { _, quota in
                    VStack(alignment: .leading, spacing: 4) {
                        HStack {
                            Text(quota.label).foregroundStyle(.secondary)
                            Spacer(minLength: 2)
                            Text("\(quota.percent)%").foregroundStyle(tone(quota.percent)).bold().monospacedDigit()
                        }
                        ProgressView(value: Double(min(100, max(0, quota.percent))), total: 100).tint(tone(quota.percent))
                        Text(quota.countdown(at: now)).foregroundStyle(.secondary).help("恢复时间 " + AgAccount.time(quota.resetAt))
                    }.frame(maxWidth: .infinity).font(.caption)
                }
            }
        }
    }
}
