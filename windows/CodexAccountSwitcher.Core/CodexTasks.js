// Runs only in the local Codex desktop window. Return task identifiers, optional
// display names and state, never chat bodies, credentials, or the rest of the RPC response.
(async function codexTasks(operation) {
    if (location.protocol !== "app:" || location.host !== "-" || location.pathname !== "/index.html") return null;
    const uuid = value => typeof value === "string" && /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(value);
    let manager, attempted = false;
    const remaining = () => Math.max(0, Math.min(3500, operation.deadline - Date.now()));

    // Current desktop builds expose a local app-server manager. Older builds
    // route the same JSON-RPC methods through the renderer's electronBridge.
    async function connect() {
        for (const script of document.scripts) {
            if (!/^app:\/\/-\/assets\/\d+\.[a-f0-9]+\.js$/.test(script.src)) continue;
            const module = await import(script.src).catch(() => null);
            const runtime = module?.__webpack_require__;
            if (!runtime?.c) continue;
            for (const item of Object.values(runtime.c)) {
                const api = item?.exports;
                if (!api || !Object.hasOwn(api, "appServices") || !Object.hasOwn(api, "setAppServices")) continue;
                const pool = api.appServices?.appServerManagers;
                if (!pool) continue;
                const local = await pool.open("local");
                manager = local?.manager;
                return local?.status === "ready" && typeof manager?.sendRequest === "function";
            }
        }
        return typeof window.electronBridge?.sendMessageFromView === "function";
    }

    async function rpc(method, params) {
        const timeoutMs = remaining();
        if (!timeoutMs) throw Error("timeout");
        const priority = ["snapshot", "quotaCheck"].includes(operation.action) ? "background" : "interactive";
        if (manager) {
            let timer;
            try {
                return await Promise.race([
                    manager.sendRequest(method, params, { priority, coalesce: false, timeoutMs }),
                    new Promise((_, reject) => { timer = setTimeout(() => reject(Error("timeout")), timeoutMs); })
                ]);
            } finally { clearTimeout(timer); }
        }
        const id = "star-task:" + crypto.randomUUID();
        const reply = await new Promise((resolve, reject) => {
            function finish(message) {
                clearTimeout(timer);
                window.removeEventListener("message", receive);
                if (message) resolve(message);
                else reject(Error("disconnected"));
            }
            function receive({ data }) {
                if (data?.type === "mcp-response" && data.hostId === "local" && data.message?.id === id) finish(data.message);
            }
            const timer = setTimeout(() => finish(null), timeoutMs);
            window.addEventListener("message", receive);
            try {
                Promise.resolve(window.electronBridge.sendMessageFromView({
                    type: "mcp-request", hostId: "local", request: { method, params, id },
                    source: "star_switcher", priority, coalesce: false, timeoutMs
                })).catch(() => finish(null));
            } catch { finish(null); }
        });
        if (reply.error) throw reply.error;
        return reply.result;
    }

    async function read(threadId) {
        const result = await rpc("thread/read", { threadId, includeTurns: false });
        return result?.thread?.id === threadId ? result.thread : null;
    }
    async function latest(threadId) {
        try {
            const page = await rpc("thread/turns/list", { threadId, limit: 1, sortDirection: "desc", itemsView: "notLoaded" });
            return page?.data?.[0];
        } catch (e) {
            if (e?.code !== -32601 && e?.code !== -32602) throw e;
            const result = await rpc("thread/read", { threadId, includeTurns: true });
            return result?.thread?.id === threadId ? result.thread.turns?.at(-1) : null;
        }
    }
    const child = t => !!(t.parentThreadId || t.source?.subAgent);
    function classify(thread) {
        const status = thread?.status;
        if (status?.type === "idle" || status?.type === "systemError") return "idle";
        if (status?.type !== "active" || !Array.isArray(status.activeFlags)) return null;
        if (status.activeFlags.some(x => !["waitingOnApproval", "waitingOnUserInput"].includes(x))) return null;
        return status.activeFlags.length ? "waiting" : "running";
    }
    async function snapshot() {
        // If a thread unloads between listing and reading, take a second
        // complete snapshot. Partial pages must never count as idle.
        for (let pass = 0; pass < 2; pass++) {
            let cursor = null, unstable = false;
            const seen = new Set(), tasks = new Map();
            do {
                const page = await rpc("thread/loaded/list", { cursor, limit: 100 });
                if (!Array.isArray(page?.data) || !page.data.every(uuid)) return null;
                for (let i = 0; i < page.data.length; i += 8) {
                    await Promise.all(page.data.slice(i, i + 8).map(async threadId => {
                        const thread = await read(threadId);
                        const state = classify(thread);
                        if (!state || tasks.has(threadId)) { unstable = true; return; }
                        if (state === "idle") return;
                        const task = { threadId, name: typeof thread.name === "string" ? thread.name.slice(0, 80) : null, waiting: state === "waiting", child: child(thread), turn: null };
                        if (!task.waiting) {
                            const turn = await latest(threadId);
                            const current = classify(await read(threadId));
                            if (current === "waiting") task.waiting = true;
                            else if (current !== "running" || turn?.status !== "inProgress" || !uuid(turn.id)) unstable = true;
                            else task.turn = turn.id;
                        }
                        tasks.set(threadId, task);
                    }));
                }
                cursor = page.nextCursor ?? null;
                if (cursor !== null && (!cursor || typeof cursor !== "string" || seen.has(cursor))) return null;
                seen.add(cursor);
            } while (cursor !== null);
            if (!unstable) return [...tasks.values()];
        }
        return null;
    }
    async function quotaCheck() {
        const { threadId, owner, turn, enabledAt } = operation;
        if (!uuid(threadId) || !Number.isSafeInteger(enabledAt) || enabledAt <= 0 || !/^[0-9a-f]{64}$/.test(owner)) return null;
        const thread = await read(threadId);
        if (!thread || child(thread)) return null;
        const last = await latest(threadId);
        const running = classify(thread) === "running" && last?.status === "inProgress" && uuid(last.id);
        const failed = ["idle", "notLoaded"].includes(thread.status?.type) && !thread.status.activeFlags?.length &&
            uuid(turn) && last?.id === turn && last.status === "failed" && last.error?.codexErrorInfo === "usageLimitExceeded" &&
            Number.isSafeInteger(last.completedAt) && last.completedAt >= enabledAt;
        if (running && turn === last.id) return { status: "tracking" };
        if (!running && !failed && turn) return { status: "idle" };
        const account = await quotaLogin();
        if (!account) return null;
        if (!running && !failed) return { status: "idle" };
        const allowed = await quotaAvailable(account);
        if (allowed == null) return null;
        if (running) {
            const current = await latest(threadId);
            if (current?.id !== last.id || current.status !== "inProgress" || classify(await read(threadId)) !== "running" ||
                await quotaLogin() !== account) return null;
            return { status: "observed", turn: last.id };
        }
        return { status: allowed ? "recovered" : "waiting", turn };
    }
    async function quotaLogin() {
        const login = await rpc("account/read", { refreshToken: false });
        const account = login?.workspaceRouting?.chatgptAccountId;
        if (login?.account?.type !== "chatgpt" || typeof login.userId !== "string" || !login.userId.trim() ||
            typeof account !== "string" || !account.trim()) return null;
        const data = new TextEncoder().encode(JSON.stringify([login.userId,account]));
        const hash = new Uint8Array(await crypto.subtle.digest("SHA-256",data));
        return [...hash].map(x => x.toString(16).padStart(2,"0")).join("") === operation.owner ? account : null;
    }
    async function quotaAvailable(account) {
        const usage = await rpc("account/rateLimits/read", { excludeResetCreditDetails: true });
        const limits = usage?.rateLimitsByLimitId?.codex ?? usage?.rateLimits;
        if (!account || usage?.accountId !== account || !limits || typeof limits !== "object" ||
            (limits.limitId != null && limits.limitId !== "codex") || typeof usage.ordinaryUsageAllowed !== "boolean" ||
            await quotaLogin() !== account) return null;
        return usage.ordinaryUsageAllowed && limits.spendControlReached !== true;
    }
    async function recover() {
        const { threadId, turn, start, end, account, email } = operation;
        const quota = operation.action === "quotaResume";
        if (quota) {
            if (typeof operation.prompt !== "string" || !operation.prompt.trim() || operation.prompt.length > 500 ||
                (await quotaCheck())?.status !== "recovered") return "skipped";
        } else if (!uuid(threadId) || !uuid(turn) || !Number.isSafeInteger(start) ||
            !Number.isSafeInteger(end) || end < start || start <= 0 || !account || !email) return "skipped";
        async function correctLogin() {
            if (quota) return !!await quotaLogin();
            const login = await rpc("account/read", { refreshToken: false });
            return login?.account?.type === "chatgpt" && login.workspaceRouting?.chatgptAccountId === account &&
                login.account.email?.toLowerCase() === email.toLowerCase();
        }
        async function interrupted() {
            if (quota) {
                const item = await latest(threadId);
                return item?.id === turn && item.status === "failed" && item.error?.codexErrorInfo === "usageLimitExceeded" &&
                    Number.isSafeInteger(item.completedAt) && item.completedAt >= operation.enabledAt;
            }
            const last = await latest(threadId);
            return last?.id === turn && last.status === "interrupted" && !last.error &&
                (last.completedAt === null || (Number.isSafeInteger(last.completedAt) &&
                    last.completedAt >= start && last.completedAt <= end));
        }
        async function emptyQueue() {
            const queue = await rpc("thread/queue/list", { threadId, limit: 1 });
            return Array.isArray(queue?.data) && !queue.data.length && !queue.nextCursor;
        }
        if (!await correctLogin()) return "pending";
        let thread = await read(threadId);
        if (!thread) return "pending";
        if (child(thread) || !await interrupted()) return "skipped";
        if (thread.status?.type === "notLoaded") {
            const resumed = await rpc("thread/resume", { threadId, excludeTurns: true });
            thread = resumed?.thread;
            if (thread?.id !== threadId) return "skipped";
        }
        const idle = t => t?.status?.type === "idle" && !t.status.activeFlags?.length && !child(t);
        if (!idle(thread) || !await emptyQueue()) return "skipped";
        // A native restart, pending approval, new message or account change
        // supersedes this attempt. Re-read after all slow preparation calls.
        if (quota && !await quotaAvailable(await quotaLogin())) return "skipped";
        const [current, same, empty] = await Promise.all([read(threadId), correctLogin(), emptyQueue()]);
        if (!idle(current) || !same || !empty || !await interrupted() || !remaining()) return "skipped";
        attempted = true;
        const sent = await rpc("turn/start", {
            threadId, input: [{ type: "text", text: quota ? operation.prompt : "请继续刚才因切换账号中断的任务，先核对已有进度，避免重复执行已完成的操作。", text_elements: [] }],
            clientUserMessageId: crypto.randomUUID(), turnTrigger: "star_switcher_resume"
        });
        const id = sent?.turn?.id;
        if (!uuid(id) || id === turn) return "uncertain";
        for (const delay of [0, 150, 400, 800]) {
            if (delay) await new Promise(resolve => setTimeout(resolve, delay));
            const last = await latest(threadId);
            if (last?.id === id) return "started";
            if (last?.id && last.id !== turn) break;
        }
        return "uncertain";
    }
    try {
        if (!await connect()) return null;
        if (operation.action === "snapshot") return await snapshot();
        if (operation.action === "quotaCheck") return await quotaCheck();
        if (operation.action === "quotaResume") return { status: await recover() };
        if (operation.action === "resume") return await recover();
    } catch { return attempted ? "uncertain" : null; }
    finally { manager?.[Symbol.dispose]?.(); }
    return null;
})
