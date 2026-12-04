// SnapFlow 密码库 - 填充脚本：由 popup 在用户点击「填充」时经 chrome.scripting
// 按需注入（不再以 content_scripts 常驻所有页面）。不与桌面端通信；
// 凭据只在填充瞬间存在，不做任何存储。

(() => {
    "use strict";

    // 把值写进输入框并派发 input/change：兼容 React/Vue 这类受控组件。
    function setNativeValue(el, value) {
        const proto = el instanceof HTMLInputElement ? HTMLInputElement.prototype
            : el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype
                : null;
        if (!proto) return;
        const setter = Object.getOwnPropertyDescriptor(proto, "value")?.setter;
        if (setter) setter.call(el, value); else el.value = value;
        el.dispatchEvent(new Event("input", { bubbles: true }));
        el.dispatchEvent(new Event("change", { bubbles: true }));
    }

    function isVisibleInput(el) {
        if (!el || el.disabled || el.readOnly || el.getClientRects().length === 0) return false;
        if (typeof el.checkVisibility === "function" && !el.checkVisibility({ opacityProperty: true, visibilityProperty: true })) {
            return false;
        }
        const style = window.getComputedStyle(el);
        return style.visibility !== "hidden" && style.display !== "none" && style.opacity !== "0";
    }

    // 单次深度遍历同时收集密码框与可见文本框，避免在复杂页面重复扫 * 两遍。
    function collectInputsDeep(root, passwordInput) {
        const passwords = [];
        const texts = [];
        const stack = [root];
        while (stack.length > 0) {
            const scope = stack.pop();
            if (!scope || !scope.querySelectorAll) continue;
            for (const el of scope.querySelectorAll("*")) {
                if (el.tagName === "INPUT") {
                    const type = (el.getAttribute("type") || "").toLowerCase();
                    if (type === "password") {
                        if (isVisibleInput(el)) passwords.push(el);
                    } else if (el !== passwordInput && (type === "text" || type === "email" || type === "" || type === "tel")) {
                        if (isVisibleInput(el)) texts.push(el);
                    }
                }
                if (el.shadowRoot) {
                    stack.push(el.shadowRoot);
                }
            }
        }
        return { passwords, texts };
    }

    // 密码框所在范围内可见、可用的文本类输入框候选（不含密码框本身）。
    function textCandidates(scope, passwordInput) {
        return collectInputsDeep(scope, passwordInput).texts;
    }

    function pickSemanticUsername(candidates) {
        return candidates.find(el => {
            const ac = (el.getAttribute("autocomplete") || "").toLowerCase();
            if (ac === "username" || ac === "email") return true;
            const hint = ((el.name || "") + " " + (el.id || "")).toLowerCase();
            return /user|email|account|login|phone|mobile/.test(hint);
        });
    }

    // 找用户名输入框，两条规则按优先级：
    // ① 语义匹配：autocomplete 指明 username/email，或 name/id 含 user/email/account/login 等词；
    // ② DOM 顺序上离密码框最近的**前序**文本框（登录表单的用户名几乎总在密码框上方）。
    // 不能笼统取"最后一个"：密码框不在 form 内时范围是全文档，页面底部的搜索框/订阅邮箱会误中。
    function findUsernameInput(passwordInput, rootTexts) {
        const form = passwordInput.closest("form");
        const candidates = form ? textCandidates(form, passwordInput) : rootTexts.filter(el => el !== passwordInput);

        const semantic = pickSemanticUsername(candidates);
        if (semantic) return semantic;

        let best = null;
        for (const el of candidates) {
            // el 在密码框之前（passwordInput 跟在 el 后面）才算前序；遍历按文档序，
            // 满足条件的最后一个即"离密码框最近的前序"。
            if (el.compareDocumentPosition(passwordInput) & Node.DOCUMENT_POSITION_FOLLOWING) {
                best = el;
            }
        }
        return best;
    }

    function fill(username, password, expectedOrigin) {
        if (expectedOrigin && window.location.origin !== expectedOrigin) {
            return { ok: false, error: "页面来源已变化，已取消填充。" };
        }

        const { passwords, texts } = collectInputsDeep(document, null);
        if (passwords.length === 0) {
            const standaloneUser = pickSemanticUsername(texts);
            if (username && standaloneUser) {
                setNativeValue(standaloneUser, username);
                standaloneUser.focus();
                return { ok: true, filledUsername: true, stepOne: true };
            }
            return { ok: false, error: "页面上没有找到可见的密码或登录账号输入框" };
        }

        const usernameInput = findUsernameInput(passwords[0], texts);
        let filledUsername = false;
        if (username && usernameInput) {
            setNativeValue(usernameInput, username);
            usernameInput.focus();
            filledUsername = true;
        }
        setNativeValue(passwords[0], password);
        return { ok: true, filledUsername };
    }

    function readForm(expectedOrigin) {
        if (expectedOrigin && window.location.origin !== expectedOrigin) {
            return { ok: false, error: "页面来源已变化，已取消读取。" };
        }

        const { passwords, texts } = collectInputsDeep(document, null);
        if (passwords.length === 0) {
            const standaloneUser = pickSemanticUsername(texts);
            if (standaloneUser && standaloneUser.value) {
                return { ok: true, username: standaloneUser.value, password: "" };
            }
            return { ok: false, error: "当前页面没有可见的密码输入框" };
        }

        const usernameInput = findUsernameInput(passwords[0], texts);
        return {
            ok: true,
            username: usernameInput ? (usernameInput.value || "") : "",
            password: passwords[0].value || "",
        };
    }

    // 填充与读取入口挂到隔离世界的 window 上（始终覆盖，防止扩展重载后残留旧闭包）。
    window.__snapflowFill = fill;
    window.__snapflowRead = readForm;
})();
