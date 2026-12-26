import AppKit
import Foundation
import SwiftUI

struct AgPanel: Identifiable {
    enum Kind: String { case add, cli, authorize, details, note, tags, group, export, switchAccount, delete, restore, purge }
    let id = UUID()
    let kind: Kind
    let accounts: [AgAccount]
    var ids: [UUID] { accounts.map(\.id) }
}

struct AgInstallPrompt: View {
    let installing: Bool
    let progress: String?
    let install: () -> Void
    @State private var confirming = false

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: "terminal").font(.title2).foregroundStyle(.blue)
            VStack(alignment: .leading, spacing: 4) {
                Text(installing ? (progress ?? "正在下载并校验官方 agy…") : "推荐安装 Antigravity CLI (agy) 查询官方额度").font(.headline)
                Text(installing ? "按官方清单校验 SHA-512，仅安装到本工具的私有目录，不修改系统 PATH。" : "可以跳过安装，额度仍可正常刷新。")
                    .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 0)
            if installing { ProgressView().controlSize(.small) }
            else {
                Button { confirming = true } label: { Label("一键安装", systemImage: "arrow.down.to.line") }
                    .buttonStyle(.borderedProminent).fixedSize()
                    .alert("安装 Antigravity CLI？", isPresented: $confirming) {
                        Button("取消", role: .cancel) {}
                        Button("继续安装", action: install)
                    } message: {
                        Text("将从 Google 下载官方 agy，按官方清单校验 SHA-512 后安装到本工具的私有目录，不修改系统 PATH。")
                    }
            }
        }
    }
}

struct AntigravityOverview: View {
    @ObservedObject var model: MacModel
    @AppStorage("ag.mask") private var masked = false
    @AppStorage("ag.list") private var list = false
    @AppStorage("ag.pageSize") private var savedPageSize = 20
    private var pageSize: Int { [20, 50, 100].contains(savedPageSize) ? savedPageSize : 20 }
    @State private var filter = AgFilter()
    @State private var selection = Set<UUID>()
    @State private var panel: AgPanel?
    @State private var page = 0
    @State private var cancellingInstall = false

    private var accounts: [AgAccount] { model.agAccounts.filter { $0.deleted == filter.trash } }
    private var trashCount: Int { model.agAccounts.filter(\.deleted).count }
    private var groups: [String] { Set(accounts.map(\.group)).sorted() }
    private var tags: [String] { Set(accounts.flatMap(\.tags)).sorted() }
    private var tiers: [String] { Set(accounts.map(\.tier)).sorted() }
    private var models: [String] { Set(accounts.flatMap(\.models)).sorted() }

    var body: some View {
        let rows = filter.rows(model.agAccounts)
        let selected = rows.filter { selection.contains($0.id) }
        let scope = selected.isEmpty ? rows : selected
        let start = page * pageSize
        let slice = Array(rows.dropFirst(start).prefix(pageSize))
        VStack(alignment: .leading, spacing: 14) {
            heading
            if let text = model.agError ?? model.agMessage, !text.isEmpty {
                HStack {
                    Image(systemName: model.agError == nil ? "checkmark.circle" : "exclamationmark.circle")
                    Text(text).textSelection(.enabled)
                    Spacer()
                    Button { model.agError = nil; model.agMessage = nil } label: { Image(systemName: "xmark") }.buttonStyle(.plain)
                }.padding(10).background((model.agError == nil ? Color.green : Color.orange).opacity(0.12), in: RoundedRectangle(cornerRadius: 10))
            }
            if !model.ready || model.agOperation == "list" {
                ProgressView("正在读取账号…").frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                if !filter.trash && model.agCliGuide.isVisible(installing: model.agOperation == "installCli") {
                    HStack {
                        AgInstallPrompt(installing: model.agOperation == "installCli", progress: model.agProgress, install: installCli)
                            .disabled(model.foreground)
                        if model.agOperation == "installCli" {
                            Button(cancellingInstall ? "正在取消…" : "取消安装") { cancelInstall() }
                                .disabled(cancellingInstall).fixedSize()
                        } else {
                            Button("配置路径") { show(.cli) }.disabled(model.foreground).fixedSize()
                            Button { model.agCliGuide.skip() } label: { Image(systemName: "xmark") }
                                .buttonStyle(.plain).help("本次运行不再提示安装").accessibilityLabel("跳过安装")
                        }
                    }.padding(10).background(.blue.opacity(0.09), in: RoundedRectangle(cornerRadius: 10))
                }
                toolbar(scope)
                selectionBar(rows: rows, selected: selected)
                if rows.isEmpty {
                    empty
                } else {
                    cards(slice)
                    pagination(start: start, count: slice.count, total: rows.count)
                }
            }
        }
        .task(id: model.ready) {
            guard model.ready else { return }
            await load()
            while !Task.isCancelled {
                await model.observeAg()
                do { try await Task.sleep(for: .seconds(10)) } catch { return }
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            Task { await model.observeAg() }
        }
        .onChange(of: rows.map(\.id)) { _, ids in
            selection.formIntersection(ids)
            if page * pageSize >= ids.count { page = max(0, (ids.count - 1) / pageSize) }
        }
        .onChange(of: filter) { _, _ in page = 0 }
        .onChange(of: pageSize) { _, _ in page = 0 }
        .sheet(item: $panel) { item in
            AgAccountPanel(model: model, panel: item, masked: masked, groups: groups, tags: tags) {
                panel = nil
                selection.removeAll()
                if item.kind == .add { filter = AgFilter() }
                if item.kind == .group { filter.group = nil }
                if item.kind == .tags { filter.tags.removeAll() }
            }
        }
    }

    private var heading: some View {
        HStack(spacing: 12) {
            Text("Antigravity").font(.largeTitle.bold())
            Text(filter.trash ? "回收站" : "账号总览").font(.title3.weight(.medium)).foregroundStyle(.secondary)
            Spacer()
            Button {
                filter = AgFilter(trash: !filter.trash)
                selection.removeAll()
            } label: {
                Label(filter.trash ? "返回账号" : "回收站 \(trashCount)", systemImage: filter.trash ? "chevron.backward" : "trash")
            }.disabled(model.agOperation == "installCli")
            if !filter.trash {
                Button { show(.add) } label: { Label("添加账号", systemImage: "plus") }
                    .buttonStyle(.borderedProminent).disabled(!model.ready || model.foreground)
            }
        }
    }

    private func toolbar(_ scope: [AgAccount]) -> some View {
        VStack(spacing: 10) {
            HStack(spacing: 10) {
                Image(systemName: "magnifyingglass").foregroundStyle(.secondary)
                TextField("搜索账号或备注…", text: $filter.search).textFieldStyle(.plain)
                if !filter.search.isEmpty {
                    Button { filter.search = "" } label: { Image(systemName: "xmark.circle.fill") }.buttonStyle(.plain)
                }
                Divider().frame(height: 18)
                Picker("布局", selection: $list) {
                    Image(systemName: "square.grid.2x2").tag(false).accessibilityLabel("卡片视图")
                    Image(systemName: "list.bullet").tag(true).accessibilityLabel("列表视图")
                }.pickerStyle(.segmented).labelsHidden().frame(width: 78)
                Button { masked.toggle() } label: { Image(systemName: masked ? "eye.slash" : "eye") }
                    .help(masked ? "显示账号" : "隐藏账号")
                if !filter.trash {
                    Button { refresh(scope) } label: {
                        if model.agRefreshes.isEmpty { Image(systemName: "arrow.clockwise") }
                        else { ProgressView().controlSize(.small) }
                    }.help(selection.isEmpty ? "刷新筛选结果" : "刷新所选账号")
                        .disabled(model.foreground || !model.agRefreshes.isEmpty || scope.isEmpty)
                    Button { show(.export, scope) } label: { Image(systemName: "square.and.arrow.up") }
                        .help(selection.isEmpty ? "导出筛选结果" : "导出所选账号").disabled(scope.isEmpty || model.foreground)
                    Button { show(.cli) } label: { Image(systemName: "gearshape") }.help("Antigravity CLI 路径").disabled(model.foreground)
                }
            }
            Divider()
            HStack(spacing: 8) {
                Menu {
                    Button("全部套餐") { filter.plans.removeAll(); filter.validOnly = false }
                    Toggle("仅正常账号", isOn: $filter.validOnly)
                    Divider()
                    ForEach(tiers, id: \.self) { tier in Toggle(tier, isOn: inclusion(tier, in: $filter.plans)) }
                } label: { Label(filter.plans.isEmpty ? "全部套餐" : "套餐 \(filter.plans.count)", systemImage: "line.3.horizontal.decrease") }
                    .fixedSize()
                Menu {
                    Button("全部标签") { filter.tags.removeAll() }
                    ForEach(tags, id: \.self) { tag in Toggle(tag, isOn: inclusion(tag, in: $filter.tags)) }
                } label: { Label(filter.tags.isEmpty ? "标签筛选" : "标签 \(filter.tags.count)", systemImage: "tag") }
                    .fixedSize()
                Spacer(minLength: 0)
                Picker("排序", selection: $filter.sort) {
                    Text("按综合配额").tag(AgFilter.Sort.overall)
                    Text("按邮箱").tag(AgFilter.Sort.email)
                    Text("按刷新时间").tag(AgFilter.Sort.updated)
                    Text("按切换时间").tag(AgFilter.Sort.switched)
                    ForEach(models, id: \.self) { name in
                        Text("按 \(name) 额度").tag(AgFilter.Sort.model(name))
                        Text("按 \(name) 恢复时间").tag(AgFilter.Sort.reset(name))
                    }
                }.labelsHidden().frame(width: 155)
                Button { filter.descending.toggle() } label: { Image(systemName: filter.descending ? "arrow.down" : "arrow.up") }
                    .help(filter.descending ? "当前降序，点击改为升序" : "当前升序，点击改为降序")
            }
        }.padding(12).background(.regularMaterial, in: RoundedRectangle(cornerRadius: 14))
            .overlay(RoundedRectangle(cornerRadius: 14).stroke(.secondary.opacity(0.15)))
    }

    private func selectionBar(rows: [AgAccount], selected: [AgAccount]) -> some View {
        HStack(spacing: 12) {
            Toggle("全选", isOn: Binding(
                get: { !rows.isEmpty && rows.count == selected.count },
                set: { selection = $0 ? Set(rows.map(\.id)) : [] }
            )).toggleStyle(.checkbox).disabled(rows.isEmpty)
            if !selected.isEmpty {
                Text("已选 \(selected.count)").foregroundStyle(.secondary)
                Spacer()
                if filter.trash {
                    Button("恢复") { show(.restore, selected) }
                    Button("永久删除", role: .destructive) { show(.purge, selected) }
                } else {
                    Button("标签") { show(.tags, selected) }
                    Button("分组") { show(.group, selected) }
                    Button("移入回收站") { show(.delete, selected) }
                }
            } else {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        groupButton("全部", nil, accounts.count)
                        ForEach(groups, id: \.self) { name in
                            groupButton(name.isEmpty ? "未分组" : name, name, accounts.filter { $0.group == name }.count)
                        }
                    }
                }
                if filter.trash && !rows.isEmpty {
                    Button("清空回收站", role: .destructive) { show(.purge, accounts) }
                }
            }
        }.disabled(model.foreground)
    }

    private func groupButton(_ title: String, _ group: String?, _ count: Int) -> some View {
        Button { filter.group = group } label: {
            Text("\(title)  \(count)").lineLimit(1).padding(.vertical, 5).padding(.horizontal, 10)
                .foregroundStyle(filter.group == group ? Color.accent(model.accent) : .secondary)
                .background((filter.group == group ? Color.accent(model.accent) : .secondary).opacity(0.12), in: Capsule())
        }.buttonStyle(.plain)
    }

    private var empty: some View {
        ContentUnavailableView {
            Label(accounts.isEmpty ? (filter.trash ? "回收站为空" : "还没有 Antigravity 账号") : "没有符合条件的账号", systemImage: filter.trash ? "trash" : "person.2")
        } description: {
            if !filter.trash && accounts.isEmpty { Text("通过浏览器授权、获取本地账号或导入文件添加账号。") }
        } actions: {
            if model.agError != nil { Button("重新读取") { Task { await load() } } }
            else if !accounts.isEmpty { Button("清除筛选") { filter = AgFilter(trash: filter.trash) } }
            else if !filter.trash { Button("添加账号") { show(.add) }.buttonStyle(.borderedProminent).disabled(model.foreground) }
        }
    }

    private func cards(_ slice: [AgAccount]) -> some View {
        ScrollView {
            LazyVGrid(columns: [list ? GridItem(.flexible()) : GridItem(.adaptive(minimum: 320), spacing: 16, alignment: .top)], spacing: 16) {
                ForEach(slice) { row in
                    AgAccountCard(row: row, selected: inclusion(row.id, in: $selection), masked: masked, compact: list,
                                  refreshing: model.agRefreshes.contains(row.id), refresh: { refresh([row]) },
                                  show: { show($0, [row]) })
                        .disabled(model.foreground)
                }
            }.padding(2)
        }.frame(maxHeight: .infinity)
    }

    private func pagination(start: Int, count: Int, total: Int) -> some View {
        HStack {
            Text("显示 \(start + 1)–\(start + count) 条，共 \(total) 条").foregroundStyle(.secondary)
            Spacer()
            Picker("每页数量", selection: $savedPageSize) {
                ForEach([20, 50, 100], id: \.self) { size in Text("\(size) 条/页").tag(size) }
            }.labelsHidden().frame(width: 100)
            Button { page -= 1 } label: { Image(systemName: "chevron.left") }.disabled(page == 0).help("上一页")
            Text("\(page + 1) / \((total + pageSize - 1) / pageSize)").monospacedDigit()
            Button { page += 1 } label: { Image(systemName: "chevron.right") }.disabled(start + count >= total).help("下一页")
        }.font(.caption)
    }

    private func inclusion<T: Hashable & Sendable>(_ value: T, in set: Binding<Set<T>>) -> Binding<Bool> {
        Binding<Bool>(get: { set.wrappedValue.contains(value) }, set: { enabled in
            if enabled { _ = set.wrappedValue.insert(value) }
            else { _ = set.wrappedValue.remove(value) }
        })
    }

    private func show(_ kind: AgPanel.Kind, _ rows: [AgAccount] = []) {
        panel = AgPanel(kind: kind, accounts: rows)
    }

    private func load() async {
        do {
            try await model.agRequest("list")
            let cutoff = Int(Date.now.timeIntervalSince1970) - 300
            let stale = model.agAccounts.filter {
                !$0.deleted && !$0.needsAuth && $0.updatedAt <= cutoff && !model.agRefreshes.contains($0.id)
            }
            if !Task.isCancelled && !stale.isEmpty { refresh(stale) }
        }
        catch { model.agError = error.localizedDescription }
    }

    private func refresh(_ rows: [AgAccount]) {
        Task {
            do { try await model.agRequest("refresh", ids: rows.map(\.id)) }
            catch { model.agError = error.localizedDescription }
        }
    }

    private func installCli() {
        Task {
            defer { cancellingInstall = false }
            do { try await model.agRequest("installCli") }
            catch {
                if cancellingInstall && error.localizedDescription == "已取消操作。" { model.agMessage = "已取消安装。" }
                else { model.agError = error.localizedDescription }
            }
        }
    }

    private func cancelInstall() {
        cancellingInstall = true
        Task {
            do { try await model.agRequest("cancel") }
            catch { cancellingInstall = false; model.agError = error.localizedDescription }
        }
    }
}
