// Offline fixtures. Evaluate the same resource that ships in both desktop builds.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { randomUUID, webcrypto, createHash } from "node:crypto";
import vm from "node:vm";

const source = await readFile(new URL("../CodexAccountSwitcher.Core/CodexTasks.js", import.meta.url), "utf8");
const threadId = randomUUID(), turn = randomUUID(), other = randomUUID(), nextTurn = randomUUID();
const operation = { action: "resume", threadId, turn, account: "local-test", email: "test@example.test", start: 100, end: 102 };
const idle = { type: "idle" }, active = { type: "active", activeFlags: [] };

function fixture(native = false) {
    const received = new Set();
    const state = {
        calls: [], sends: 0, status: idle, last: { id: turn, status: "interrupted", completedAt: 101 },
        account: operation.account, email: operation.email, queued: false,
        handle(method, params) {
            switch (method) {
                case "thread/loaded/list": return params.cursor ? { data: [threadId] } : { data: [other], nextCursor: "page2" };
                case "thread/read": return { thread: { id: params.threadId, status: params.threadId === other ? idle : this.status, ...this.extra } };
                case "thread/turns/list": return { data: [this.last] };
                case "thread/queue/list": return { data: this.queued ? [{}] : [] };
                case "thread/resume": this.status = idle; return { thread: { id: threadId, status: idle } };
                case "account/rateLimits/read": return { accountId: this.account, ordinaryUsageAllowed: this.allowed, rateLimits: { limitId:"codex", spendControlReached: !!this.blocked } };
                case "account/read": return { userId:"person", account: { type: "chatgpt", email: this.email }, workspaceRouting: { chatgptAccountId: this.account } };
                case "turn/start":
                    this.sends++;
                    assert.equal(params.threadId, threadId);
                    assert.equal(params.input.length, 1);
                    assert.match(params.input[0].text, /核对已有进度/);
                    this.last = { id: nextTurn, status: "inProgress" };
                    return { turn: this.last };
                default: throw Error("unexpected operation");
            }
        }
    };
    const window = {
        addEventListener: (_, handler) => received.add(handler),
        removeEventListener: (_, handler) => received.delete(handler),
        electronBridge: {
            sendMessageFromView({ type, hostId, request: { id, method, params } }) {
                assert.equal(type, "mcp-request");
                assert.equal(hostId, "local");
                state.calls.push(method);
                const message = { id, result: state.handle(method, params) };
                for (const handler of received) handler({ data: { type: "mcp-response", hostId, message } });
            }
        }
    };
    const page = { protocol: "app:", host: "-", pathname: "/index.html" };
    const scripts = native ? [{ src: "app://-/assets/124.00acd.js" }] : [];
    const manager = {
        async sendRequest(method, params, options) {
            assert.equal(options.coalesce, false);
            state.calls.push(method);
            return state.handle(method, params);
        }
    };
    async function loadDesktopAsset() {
        const appServerManagers = { async open(host) {
            assert.equal(host, "local");
            return { status: "ready", manager };
        } };
        const api = { appServices: { appServerManagers }, setAppServices() {} };
        return { __webpack_require__: { c: { 1: { exports: api } } } };
    }
    // The only import in the renderer is an app:// bundle, unavailable to Node.
    const execute = vm.runInNewContext(native ? source.replace("import(script.src)", "loadDesktopAsset()") : source, {
        location: page, window: native ? {} : window, document: { scripts }, loadDesktopAsset,
        setTimeout, clearTimeout, TextEncoder, crypto: webcrypto });
    state.run = async (data = operation) => {
        const response = await execute({ deadline: Date.now() + 5000, ...data });
        assert.equal(received.size, 0);
        return structuredClone(response);
    };
    return state;
}
const snapshot = { action: "snapshot" };
for (const native of [false,true]) {
    const f = fixture(native);
    const owner = createHash("sha256").update(JSON.stringify(["person",operation.account])).digest("hex");
    const check = { action:"quotaCheck", threadId, owner, enabledAt:100 };
    const send = { ...check, action:"quotaResume", turn, prompt:"请核对已有进度并继续" };
    f.status = active; f.last = { id:turn, status:"inProgress" }; f.allowed = false;
    assert.deepEqual(await f.run(check),{status:"observed",turn});
    assert.equal((await f.run({...check,turn})).status,"tracking");
    f.status = idle;
    f.last = {id:turn,status:"failed",completedAt:101,error:{codexErrorInfo:"usageLimitExceeded"}};
    assert.equal((await f.run(check)).status,"idle");
    assert.equal((await f.run({...check,turn})).status,"waiting");
    f.allowed = true;
    assert.equal((await f.run({...check,turn})).status,"recovered");
    for (const change of [{turn:other},{owner:"0".repeat(64)},{enabledAt:105}])
        assert.notEqual((await f.run({...send,...change}))?.status,"started");
    for (const [key,value] of [["queued",true],["blocked",true],["account","wrong"],["status",{type:"active",activeFlags:["waitingOnApproval"]}],
        ["extra",{parentThreadId:other}],["last",{...f.last,error:{codexErrorInfo:"other"}}]]) {
        const prior = f[key]; f[key] = value;
        assert.notEqual((await f.run(send))?.status,"started"); f[key] = prior;
    }
    assert.equal(f.sends,0);
    f.status = {type:"notLoaded"};
    assert.equal((await f.run(send)).status,"started");
    assert.notEqual((await f.run(send))?.status,"started");
    assert.equal(f.sends,1);
}
{
    const f = fixture(true);
    f.status = active;
    f.last.status = "inProgress";
    assert.equal((await f.run(snapshot))[0].turn, turn);
    f.status = idle;
    f.last.status = "interrupted";
    assert.equal(await f.run(), "started");
    assert.equal(f.sends, 1);
}
for (const native of [false, true]) {
    const f = fixture(native);
    assert.deepEqual(await f.run(snapshot), []);
    f.status = active;
    f.last.status = "inProgress";
    const task = { threadId, turn, waiting: false, child: false };
    assert.deepEqual(await f.run(snapshot), [{ ...task, name: null }]);
    for (const [input, expected] of [["检查切号", "检查切号"], ["会".repeat(81), "会".repeat(80)], [42, null]]) {
        f.extra = { name: input, preview: "do not expose conversation content" };
        assert.deepEqual(await f.run(snapshot), [{ ...task, name: expected }]);
    }
    f.extra = { parentThreadId: other };
    assert.equal((await f.run(snapshot))[0].child, true);
    for (const flag of ["waitingOnApproval", "waitingOnUserInput"]) {
        f.status = { type: "active", activeFlags: [flag] };
        assert.equal((await f.run(snapshot))[0].waiting, true);
    }
    f.status = { type: "active", activeFlags: ["futureFlag"] };
    assert.equal(await f.run(snapshot), null);
    f.status = { type: "notLoaded" };
    assert.equal(await f.run(snapshot), null);
    assert.equal(f.sends, 0);
}
{
    const f = fixture();
    f.handle = () => ({ data: [], nextCursor: "repeat" });
    assert.equal(await f.run(snapshot), null);
}
for (const status of [idle, { type: "notLoaded" }]) {
    const f = fixture();
    f.status = status;
    if (status === idle) f.last.completedAt = null; // forced exit
    assert.equal(await f.run(), "started");
    assert.equal(await f.run(), "skipped");
    assert.equal(f.sends, 1);
    assert.equal(f.calls.includes("thread/resume"), status.type === "notLoaded");
}
for (const edit of [
    { status: active }, { status: { type: "active", activeFlags: ["waitingOnApproval"] } },
    { status: { type: "active", activeFlags: ["waitingOnUserInput"] } },
    { queued: true }, { extra: { parentThreadId: other } }, { account: "other" }, { email: "someone@example.test" },
    ...["completed", "failed", "cancelled", "inProgress"].map(status => ({ last: { id: turn, status } })),
    ...[{ id: other }, { completedAt: 99 }, { completedAt: 103 }, { error: { code: "test" } }]
        .map(change => ({ last: { id: turn, status: "interrupted", completedAt: 101, ...change } }))
]) {
    const f = Object.assign(fixture(), edit);
    assert.ok(["pending", "skipped"].includes(await f.run()));
    assert.equal(f.sends, 0);
}
for (const change of ["thread/read", "thread/turns/list", "account/read", "thread/queue/list"]) {
    const f = fixture(), handle = f.handle;
    let count = 0;
    f.handle = function (method, params) {
        if (method === change && ++count === 2) {
            if (change === "thread/read") this.status = active;
            if (change === "thread/turns/list") this.last.id = other;
            if (change === "account/read") this.account = "another";
            if (change === "thread/queue/list") this.queued = true;
        }
        return handle.call(this, method, params);
    };
    assert.equal(await f.run(), "skipped");
    assert.equal(f.sends, 0);
}
{
    const f = fixture(), handle = f.handle;
    f.handle = function (method, params) {
        const reply = handle.call(this, method, params);
        if (method === "turn/start") throw Error("lost response");
        return reply;
    };
    assert.equal(await f.run(), "uncertain");
    assert.equal(f.sends, 1);
}
console.log("PASS: desktop RPC fixtures, bounded display names, pagination, approval and input, stale turns, queue/account races, interrupted-only resume, lost acknowledgement.");
