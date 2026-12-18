import Foundation
import Testing
@testable import StarCodexSwitcher

private func overviewFixture() throws -> [AgAccount] {
    let json = #"""
    {"accounts":[
      {"id":"00000000-0000-0000-0000-000000000001","email":"one@example.test","name":"","plan":"ULTRA 20X","quotas":[{"model":"Gemini","window":"5h","percent":90,"resetAt":3600},{"model":"Gemini","window":"Weekly","percent":20,"resetAt":86400}],"updatedAt":1000,"current":false,"note":"","tags":["开发"],"group":"个人","deletedAt":0,"error":"","needsAuth":false,"lastUsed":500},
      {"id":"00000000-0000-0000-0000-000000000002","email":"two@example.test","name":"","plan":"FREE","quotas":[],"updatedAt":1100,"current":true,"note":"","tags":[],"group":"","deletedAt":0,"error":"","needsAuth":false,"lastUsed":1000},
      {"id":"00000000-0000-0000-0000-000000000003","email":"hidden@example.test","name":"","plan":"PRO","quotas":[],"updatedAt":1000,"current":false,"note":"","tags":["开发"],"group":"个人","deletedAt":1234,"error":"","needsAuth":false,"lastUsed":0},
      {"id":"00000000-0000-0000-0000-000000000004","email":"blocked@example.test","name":"","plan":"PRO","quotas":[],"updatedAt":1100,"current":false,"note":"","tags":["开发"],"group":"工作","deletedAt":0,"error":"","needsAuth":false,"lastUsed":0,"requiresVerification":true,"verificationUrl":"https://accounts.google.com/"}
    ],"content":null,"cliAvailable":true}
    """#
    let reply = try JSONDecoder().decode(MacReply.self, from: Data(json.utf8))
    #expect(reply.content == nil)
    #expect(reply.cliAvailable == true)
    return try #require(reply.accounts)
}

@Test func agOverviewSeparatesTrashAndScopesSelections() throws {
    let accounts = try overviewFixture()
    #expect(accounts[0].canSwitch)
    #expect(!accounts[2].canSwitch)
    #expect(!accounts[3].canSwitch)
    #expect(accounts[3].verificationLink?.host == "accounts.google.com")
    var filter = AgFilter()
    #expect(filter.rows(accounts).map(\.email) == ["two@example.test", "one@example.test", "blocked@example.test"])
    filter.tags = ["开发"]
    #expect(filter.rows(accounts).count == 2)
    filter.validOnly = true
    #expect(filter.rows(accounts).map(\.id) == [accounts[0].id])
    filter.group = "个人"
    filter.search = "  OnE@"
    #expect(filter.rows(accounts).count == 1)
    filter.plans = ["FREE"]
    #expect(filter.rows(accounts).isEmpty)
    let trash = AgFilter(trash: true).rows(accounts)
    #expect(trash.map(\.id) == [accounts[2].id])
}

@Test func agQuotasAndPrivateLabelsUseBridgeValues() throws {
    let account = try overviewFixture()[0]
    #expect(account.score() == 55)
    #expect(account.models == ["Gemini"])
    #expect(account.quotas[0].countdown(at: Date(timeIntervalSince1970: 0)) == "1小时 0分")
    #expect(account.quotas[1].countdown(at: Date(timeIntervalSince1970: 86400)) == "待刷新")
    #expect(account.address(masked: true) == "o***e@e***.test")
    #expect(account.address(masked: false) == account.email)
    #expect(AgQuota(model: "Claude", percent: 0, resetAt: 0, window: "").label == "剩余")
}

@Test func agEditingMetadataPreservesOtherFields() throws {
    let group = try AgEdit(group: "").json()
    #expect(group == #"{"group":""}"#)
    let tags = try AgEdit(tags: ["开发"]).json()
    let values = try JSONDecoder().decode([String: [String]].self, from: Data(tags.utf8))
    #expect(values == ["tags": ["开发"]])
}

@Test func agSavedRefreshIsExplicitAndScoped() throws {
    let accounts = try overviewFixture()
    let raw = #"""
    {"message":"已处理 1 条记录。另有 1 条未导入。","refreshIds":["00000000-0000-0000-0000-000000000001","00000000-0000-0000-0000-000000000003","00000000-0000-0000-0000-000000000001"]}
    """#
    var reply = try JSONDecoder().decode(MacReply.self, from: Data(raw.utf8))
    reply.accounts = accounts
    for action in ["authorize", "local", "import"] {
        #expect(reply.savedRefreshTargets(for: action) == [accounts[0].id])
    }
    #expect(reply.savedRefreshTargets(for: "refresh").isEmpty)
    #expect(reply.savedRefreshTargets(for: "list").isEmpty)
    #expect(reply.message == "已处理 1 条记录。另有 1 条未导入。")
    reply.refreshIds = []
    #expect(reply.savedRefreshTargets(for: "import").isEmpty)
    reply.refreshIds = nil
    #expect(reply.savedRefreshTargets(for: "authorize").isEmpty)
}
