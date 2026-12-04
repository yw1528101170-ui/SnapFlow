export const CDN = "https://snapflow.local/vditor";

const listeners = new Map();
let tipTimer = null;

export function post(type, payload = "") {
  if (!window.chrome || !window.chrome.webview) {
    return;
  }
  window.chrome.webview.postMessage(
    JSON.stringify({
      type,
      payload: payload === undefined ? "" : payload,
    })
  );
}

export function onHostMessage(type, handler) {
  let list = listeners.get(type);
  if (!list) {
    list = [];
    listeners.set(type, list);
  }
  list.push(handler);
}

export function initBridgeListener() {
  if (!window.chrome || !window.chrome.webview) {
    return;
  }
  window.chrome.webview.addEventListener("message", (event) => {
    let msg = null;
    try {
      msg = JSON.parse(event.data);
    } catch {
      post("error", "宿主消息无法解析");
      return;
    }
    if (!msg || !msg.type) {
      return;
    }
    const list = listeners.get(msg.type);
    if (!list || !list.length) {
      return;
    }
    for (const handler of list) {
      try {
        handler(msg.payload);
      } catch (err) {
        post("error", String(err && err.message ? err.message : err));
      }
    }
  });
}

export function isComposing(e) {
  return Boolean(e && (e.isComposing || e.keyCode === 229));
}

export function showTip(text, holdMs = 0) {
  const tip = document.getElementById("sfTip");
  if (!tip || !text) {
    return;
  }
  tip.textContent = text;
  tip.classList.add("sf-show");
  if (tipTimer) {
    clearTimeout(tipTimer);
    tipTimer = null;
  }
  if (holdMs > 0) {
    tipTimer = setTimeout(() => {
      tip.classList.remove("sf-show");
      tipTimer = null;
    }, holdMs);
  }
}

export function hideTip() {
  const tip = document.getElementById("sfTip");
  if (tipTimer) {
    clearTimeout(tipTimer);
    tipTimer = null;
  }
  if (tip) {
    tip.classList.remove("sf-show");
  }
}

export function hideBoot() {
  const boot = document.getElementById("sfBoot");
  if (!boot) {
    return;
  }
  boot.classList.add("sf-boot-hide");
  setTimeout(() => {
    if (boot.parentNode) {
      boot.parentNode.removeChild(boot);
    }
  }, 240);
}
