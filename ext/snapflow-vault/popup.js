// SnapFlow 密码库 - popup：状态展示 + 当前站点凭据列表 + 填充 + 生成器。
// 每次打开 popup 都会经原生消息与桌面端通信（sendNativeMessage 每条拉起一次宿主，
// 宿主进程只做 stdio↔管道转发，开销可忽略）。

const HOST = "com.snapflow.vault";

// 桌面端挂起时原生消息可能永不回应：普通请求 10 秒超时；配对弹窗等待 65 秒（略大于桌面端 60 秒）。
const NATIVE_TIMEOUT_MS = 10000;
const PAIR_TIMEOUT_MS = 65000;

let tokenPromise = null;

// 关联令牌：首次生成后存在扩展本地，桌面端只存其哈希。
function getToken() {
    if (tokenPromise) return tokenPromise;
    tokenPromise = (async () => {
        const store = await chrome.storage.local.get("token");
        if (store.token && store.token.length >= 32) return store.token;
        const bytes = new Uint8Array(32);
        crypto.getRandomValues(bytes);
        const token = [...bytes].map(b => b.toString(16).padStart(2, "0")).join("");
        await chrome.storage.local.set({ token });
        return token;
    })().catch((err) => {
        tokenPromise = null;
        throw err;
    });
    return tokenPromise;
}

function sendNative(message, timeoutMs = NATIVE_TIMEOUT_MS) {
    let timer;
    const timeout = new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error("桌面端响应超时")), timeoutMs);
    });
    const native = chrome.runtime.sendNativeMessage(HOST, message);
    // race 超时后底层 native promise 稍后 reject 会变成 unhandledrejection：
    // 挂一个空 catch 让超时结果成为唯一结局。
    native.catch(() => {});
    return Promise.race([native, timeout])
        .finally(() => clearTimeout(timer));
}

function setDot(kind, text) {
    document.getElementById("dot").className = kind;
    document.getElementById("status").textContent = text;
}

function setHint(html) {
    const el = document.getElementById("hint");
    if (!html) { el.hidden = true; el.innerHTML = ""; return; }
    el.hidden = false;
    el.innerHTML = html;
}

// 错误路径上清掉列表里的「读取中…」：留着会与红色错误提示自相矛盾。
function clearList() {
    const list = document.getElementById("list");
    list.className = "";
    list.textContent = "";
}

// 动态内容（错误消息等）拼进 innerHTML 前必须转义：popup 是特权页面。
const esc = (s) => String(s).replace(/[&<>"']/g, c => (
    { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

function notEnabledHint() {
    setDot("warn", "未启用");
    setHint("在 SnapFlow 设置 → 密码库 中启用「浏览器自动填充」，并确认已填写本扩展 ID。");
}

function disconnectedHint(detail) {
    setDot("err", "未连接");
    setHint("无法连接 SnapFlow 桌面端。请确认：<br>1. SnapFlow 正在运行<br>2. 设置 → 密码库 → 浏览器自动填充已启用"
        + (detail ? "<br><code>" + esc(String(detail).slice(0, 120)) + "</code>" : ""));
}

// 桥协议错误 reason → 用户可读的提示（与桌面端 VaultBridge 的错误码一一对应）。
function describeBridgeError(result) {
    switch (result && result.reason) {
        case "rate-limited":
            return Number.isFinite(Number(result.retryAfterSeconds)) && Number(result.retryAfterSeconds) > 0
                ? `请求过于频繁，已暂停 ${esc(Number(result.retryAfterSeconds))} 秒，稍后再试。`
                : "请求过于频繁，稍后再试。";
        case "vault-blocked":
            return "密码库文件无法打开（版本过新或已损坏）。请在 SnapFlow 密码库窗口中按指引处理。"
                + (result.detail ? `<br><code>${esc(result.detail)}</code>` : "");
        case "integration-disabled":
            notEnabledHint();
            return null;
        case "not-paired":
            return "当前扩展尚未与桌面端关联，请先在弹窗完成首次关联确认。";
        case "bad-url":
            return "当前页面地址无效或不支持保存。";
        case "bad-fields":
            return "输入字段为空或超出长度限制。";
        case "message-too-large":
            return "请求消息超过大小限制。";
        default:
            return "桌面端返回异常：<code>" + esc(JSON.stringify(result).slice(0, 140)) + "</code>";
    }
}

async function pairIfNeeded(token) {
    // 未关联时触发桌面端确认弹窗；用户批准后 get-logins 即可用。
    const browser = navigator.userAgent.includes("Edg/") ? "Edge" : "Chrome";
    return sendNative({ type: "hello", token, name: `${browser} · SnapFlow 扩展` }, PAIR_TIMEOUT_MS);
}

async function fetchLogins(url, { preserveOnError = false } = {}) {
    const token = await getToken();

    let status;
    try {
        status = await sendNative({ type: "status" });
    } catch (err) {
        if (!preserveOnError) clearList();
        disconnectedHint(err.message || err);
        return null;
    }
    if (status.integration === false) {
        clearList();
        notEnabledHint();
        return null;
    }

    let result;
    try {
        result = await sendNative({ type: "get-logins", token, url });
    } catch (err) {
        if (!preserveOnError) clearList();
        disconnectedHint(err.message || err);
        return null;
    }
    if (result.type === "error") {
        if (result.reason === "not-paired") {
            clearList();
            // 首次连接：走关联确认（桌面端会弹窗）。
            let paired;
            try {
                paired = await pairIfNeeded(token);
            } catch (err) {
                disconnectedHint(err.message || err);
                return null;
            }
            if (paired.type === "error") {
                setDot("warn", "未关联");
                setHint(paired.reason === "pair-busy"
                    ? "已有一个关联确认在等待，先在桌面端完成那个确认再重试。"
                    : paired.reason === "vault-locked"
                        ? "密码库已锁定，无法关联。先在 SnapFlow 中解锁（Alt+P），再重开本弹窗。"
                        : "关联被拒绝或超时。重试：重新打开本弹窗。");
                return null;
            }
            if (paired.type !== "hello-result" || !paired.ok) {
                setDot("warn", "未关联");
                setHint(paired.reason === "vault-locked"
                    ? "密码库已锁定，无法关联。先在 SnapFlow 中解锁（Alt+P），再重开本弹窗。"
                    : "关联被拒绝或超时。重试：重新打开本弹窗。");
                return null;
            }
            try {
                result = await sendNative({ type: "get-logins", token, url });
            } catch (err) {
                disconnectedHint(err.message || err);
                return null;
            }
        } else {
            if (!preserveOnError) clearList();
            const hint = describeBridgeError(result);
            if (hint === null) {
                clearList();
                return null; // notEnabledHint 已展示。
            }
            setDot("err", "错误");
            setHint(hint);
            return null;
        }
    }

    if (result.type !== "logins") {
        if (!preserveOnError) clearList();
        setDot("err", "错误");
        setHint(describeBridgeError(result) || "桌面端返回异常。");
        return null;
    }

    if (result.locked) {
        setDot("warn", "已锁定");
        setHint("密码库已锁定。打开 SnapFlow 密码库窗口（Alt+P）解锁后再试。");
        const list = document.getElementById("list");
        list.className = "empty";
        list.textContent = "解锁后重开本弹窗即可填充";
        return null;
    }

    setDot("ok", "已连接");
    return result.entries;
}

async function verifyTabOrigin(tabId) {
    if (!tabId || !activeTab?.url) return null;
    const currentTab = await chrome.tabs.get(tabId);
    if (!currentTab?.url) return null;
    if (new URL(currentTab.url).origin !== new URL(activeTab.url).origin) {
        return null;
    }
    return currentTab.url;
}

let activeTab = null;
let totpTimer = null;

function formatTotp(code) {
    if (!code) return "";
    return code.length === 6 ? `${code.slice(0, 3)} ${code.slice(3)}` : code;
}

function stopTotpTicker() {
    if (totpTimer) {
        clearInterval(totpTimer);
        totpTimer = null;
    }
}

function startTotpTicker() {
    stopTotpTicker();
    const badges = [...document.querySelectorAll(".totp-ttl[data-ttl]")];
    if (badges.length === 0) return;

    totpTimer = setInterval(async () => {
        let expired = false;
        for (const el of badges) {
            const next = Number(el.dataset.ttl || "0") - 1;
            if (next <= 0) {
                expired = true;
                el.dataset.ttl = "0";
                el.textContent = "0s";
            } else {
                el.dataset.ttl = String(next);
                el.textContent = `${next}s`;
            }
        }
        if (expired && activeTab?.url) {
            stopTotpTicker();
            try {
                const entries = await fetchLogins(activeTab.url, { preserveOnError: true });
                if (entries !== null) {
                    renderEntries(entries, activeTab.id);
                }
            } catch (err) {
                disconnectedHint(err.message || err);
            }
        }
    }, 1000);
}

function renderEntries(entries, tabId) {
    stopTotpTicker();
    const list = document.getElementById("list");
    list.className = "";
    list.innerHTML = "";
    if (!entries || entries.length === 0) {
        list.className = "empty";
        list.textContent = "当前站点没有匹配的条目";
        return;
    }

    for (const entry of entries) {
        const row = document.createElement("div");
        row.className = "entry";
        const text = document.createElement("div");
        text.style.minWidth = "0";
        const title = document.createElement("div");
        title.className = "title";
        title.textContent = entry.title || "(无标题)";
        const sub = document.createElement("div");
        sub.className = "sub";
        sub.textContent = entry.username || entry.url || "";
        text.append(title, sub);

        if (entry.totpCode) {
            const totpRow = document.createElement("div");
            totpRow.className = "totp-row";
            const codeSpan = document.createElement("span");
            codeSpan.textContent = formatTotp(entry.totpCode);
            const ttlSpan = document.createElement("span");
            ttlSpan.className = "totp-ttl";
            const rawTtl = entry.totpRemainingSeconds == null ? 30 : Math.max(1, Number(entry.totpRemainingSeconds) || 0);
            const ttl = Number.isFinite(rawTtl) ? rawTtl : 30;
            ttlSpan.dataset.ttl = String(ttl);
            ttlSpan.textContent = `${ttl}s`;
            const copyTotp = document.createElement("button");
            copyTotp.className = "totp-copy";
            copyTotp.type = "button";
            copyTotp.textContent = "复制码";
            copyTotp.addEventListener("click", async (e) => {
                e.stopPropagation();
                try {
                    await navigator.clipboard.writeText(entry.totpCode);
                    copyTotp.textContent = "已复制";
                    setTimeout(() => { copyTotp.textContent = "复制码"; }, 900);
                } catch {
                    setHint("无法写入剪贴板。");
                }
            });
            totpRow.append(codeSpan, ttlSpan, copyTotp);
            text.append(totpRow);
        }

        const actions = document.createElement("div");
        actions.className = "entry-actions";
        const button = document.createElement("button");
        button.className = "fill-btn";
        button.textContent = "填充";
        button.addEventListener("click", async () => {
            if (button.disabled) return;
            button.disabled = true;
            try {
                // 填充前二次校验标签页当前 URL 与页面内部 origin，防止弹窗打开期间页面重定向跨站注入凭据（TOCTOU）。
                const verifiedUrl = await verifyTabOrigin(tabId);
                if (!verifiedUrl) {
                    button.textContent = "已拦截";
                    button.disabled = false;
                    setHint("页面地址已发生变化，已阻止填充以防跨站泄漏。");
                    return;
                }
                const expectedOrigin = new URL(verifiedUrl).origin;

                await chrome.scripting.executeScript({
                    target: { tabId },
                    files: ["content.js"],
                });
                const injection = await chrome.scripting.executeScript({
                    target: { tabId },
                    func: (username, password, origin) => window.__snapflowFill(username, password, origin),
                    args: [entry.username, entry.password, expectedOrigin],
                });
                const result = injection?.[0]?.result;
                button.textContent = result?.ok ? "已填 ✓" : "失败";
                if (result?.ok === false && result?.error) {
                    button.disabled = false;
                    setHint(esc(result.error));
                    return;
                }
            } catch {
                // 浏览器内置页（chrome://、Web Store 等）不可注入。
                button.textContent = "失败";
                button.disabled = false;
                setHint("这个页面无法注入填充脚本；请确认当前页面是普通网页而不是浏览器内置页面。");
                return;
            }
            setTimeout(() => window.close(), 600);
        });
        actions.append(button);
        row.append(text, actions);
        list.appendChild(row);
    }

    startTotpTicker();
}

async function init() {
    try {
        const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
        activeTab = tab || null;
        if (!tab?.url || !/^https?:/i.test(tab.url)) {
            setDot("warn", "不可用");
            document.getElementById("list").textContent = "当前页面不支持填充（仅 http/https）";
            document.getElementById("toggleSave").hidden = true;
            return;
        }

        try {
            const parsed = new URL(tab.url);
            document.getElementById("saveTitle").value = parsed.hostname.replace(/^www\./i, "");
        } catch { }

        const entries = await fetchLogins(tab.url);
        if (entries !== null) {
            renderEntries(entries, tab.id);
        }
    } catch (err) {
        clearList();
        setDot("err", "错误");
        setHint("弹窗初始化失败：<code>" + esc(String(err && err.message || err).slice(0, 120)) + "</code>");
    }
}

document.getElementById("toggleSave").addEventListener("click", () => {
    const panel = document.getElementById("savePanel");
    panel.hidden = !panel.hidden;
});

document.getElementById("readFormBtn").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    if (!activeTab?.id || btn.disabled) return;
    btn.disabled = true;
    try {
        const verifiedUrl = await verifyTabOrigin(activeTab.id);
        if (!verifiedUrl) {
            setHint("页面地址已发生变化，已取消读取表单。");
            return;
        }
        await chrome.scripting.executeScript({ target: { tabId: activeTab.id }, files: ["content.js"] });
        const res = await chrome.scripting.executeScript({
            target: { tabId: activeTab.id },
            func: (origin) => window.__snapflowRead(origin),
            args: [new URL(verifiedUrl).origin],
        });
        const data = res?.[0]?.result;
        if (!data?.ok) {
            setHint(esc(data?.error || "未能从页面读取表单"));
            return;
        }
        if (data.username) document.getElementById("saveUser").value = data.username;
        if (data.password) document.getElementById("savePass").value = data.password;
        setHint("");
    } catch {
        setHint("无法从当前页面读取表单（可能是浏览器受限页面）。");
    } finally {
        btn.disabled = false;
    }
});

document.getElementById("useGenBtn").addEventListener("click", () => {
    const gen = document.getElementById("genOut").value;
    if (gen) {
        document.getElementById("savePass").value = gen;
    } else {
        setHint("请先点击下方「生成」按钮生成密码。");
    }
});

document.getElementById("saveSubmitBtn").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    if (!activeTab?.url || !activeTab?.id || btn.disabled) return;
    const title = document.getElementById("saveTitle").value.trim();
    const username = document.getElementById("saveUser").value.trim();
    const password = document.getElementById("savePass").value;
    if (!password) {
        setHint("密码不能为空。");
        return;
    }

    btn.disabled = true;
    try {
        const verifiedUrl = await verifyTabOrigin(activeTab.id);
        if (!verifiedUrl) {
            setHint("页面地址已发生变化，已取消保存以防站点错配。");
            return;
        }
        const token = await getToken();
        const res = await sendNative({
            type: "save-login",
            token,
            title,
            url: verifiedUrl,
            username,
            password,
        });
        if (res.type === "save-result" && res.ok) {
            document.getElementById("savePanel").hidden = true;
            document.getElementById("savePass").value = "";
            setHint(res.created ? "已保存到 SnapFlow 密码库。" : "已更新匹配条目密码。");
            const entries = await fetchLogins(verifiedUrl, { preserveOnError: true });
            if (entries !== null) renderEntries(entries, activeTab.id);
        } else if (res.locked) {
            setHint("密码库已锁定，请先在桌面端解锁（Alt+P）再保存。");
        } else {
            setHint(describeBridgeError(res) || "保存失败。");
        }
    } catch (err) {
        disconnectedHint(err.message || err);
    } finally {
        btn.disabled = false;
    }
});

document.getElementById("genBtn").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    if (btn.disabled) return;
    btn.disabled = true;
    const kind = document.getElementById("genKind").value;
    // 词数与桌面端推荐口径一致（6 词 ≈ 77 bit）。
    const request = kind === "phrase" ? { type: "generate", words: 6 } : { type: "generate", length: 16 };
    try {
        const result = await sendNative(request);
        const output = document.getElementById("genOut");
        if (result.password) {
            output.value = result.password;
        } else {
            output.value = "";
            setHint(result.reason === "generate-failed" ? "生成失败，请重试。" : "桌面端返回异常，请重试。");
        }
    } catch {
        document.getElementById("genOut").value = "";
        setHint("生成失败：桌面端未连接");
    } finally {
        btn.disabled = false;
    }
});

document.getElementById("genCopy").addEventListener("click", async () => {
    const value = document.getElementById("genOut").value;
    if (value) {
        try {
            await navigator.clipboard.writeText(value);
            document.getElementById("genCopy").textContent = "已复制";
            setTimeout(() => { document.getElementById("genCopy").textContent = "复制"; }, 900);
        } catch {
            setHint("无法写入剪贴板。");
        }
    }
});

init();
