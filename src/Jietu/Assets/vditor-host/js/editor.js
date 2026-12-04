import { CDN, post } from "./bridge.js";

let editor = null;
let mountPromise = null;
let scriptPromise = null;
let suppressToken = 0;
let suppressInput = false;
let pendingMountValue = null;
let changeTimer = null;
let changePending = false;
let cachedInputValue = null;
let focusEnabled = false;
let currentTheme = "light";
let onInputCallback = null;

function hasFullVditor() {
  return (
    typeof window.Vditor === "function" &&
    window.Vditor.prototype &&
    typeof window.Vditor.prototype.setValue === "function"
  );
}

function loadEditorScript() {
  if (hasFullVditor()) {
    return Promise.resolve();
  }
  if (scriptPromise) {
    return scriptPromise;
  }
  scriptPromise = new Promise((resolve, reject) => {
    const script = document.createElement("script");
    script.src = CDN + "/dist/index.min.js";
    script.async = true;
    script.onload = () => resolve();
    script.onerror = () => {
      scriptPromise = null;
      reject(new Error("无法加载编辑器脚本 index.min.js"));
    };
    document.head.appendChild(script);
  });
  return scriptPromise;
}

export function isEditorMounted() {
  return editor !== null;
}

function isPaneVisible(node) {
  if (!node) {
    return false;
  }
  if (typeof getComputedStyle === "function") {
    const cs = getComputedStyle(node);
    if (cs && cs.display === "none") {
      return false;
    }
  }
  return !node.style || node.style.display !== "none";
}

export function getEditorEditableHost() {
  const candidates = [
    ["#sfEditorHost .vditor-ir", "#sfEditorHost .vditor-ir .vditor-reset"],
    ["#sfEditorHost .vditor-wysiwyg", "#sfEditorHost .vditor-wysiwyg .vditor-reset"],
    ["#sfEditorHost .vditor-sv", "#sfEditorHost .vditor-sv .vditor-reset"],
  ];
  for (const [paneSel, resetSel] of candidates) {
    const pane = document.querySelector(paneSel);
    if (pane && isPaneVisible(pane)) {
      const reset = document.querySelector(resetSel);
      if (reset) {
        return reset;
      }
    }
  }
  return (
    document.querySelector("#sfEditorHost .vditor-ir .vditor-reset") ||
    document.querySelector("#sfEditorHost .vditor-reset")
  );
}

export function getEditorScroller() {
  const panes = [
    document.querySelector("#sfEditorHost .vditor-ir"),
    document.querySelector("#sfEditorHost .vditor-wysiwyg"),
    document.querySelector("#sfEditorHost .vditor-sv"),
  ];
  for (const pane of panes) {
    if (pane && isPaneVisible(pane)) {
      return pane;
    }
  }
  return document.querySelector("#sfEditorHost .vditor-ir") || document.querySelector("#sfEditorHost .vditor-content");
}

export async function ensureEditorMounted({ theme = "light", initialValue = "", onInput, onModeSwitch } = {}) {
  currentTheme = theme;
  if (onInput) {
    onInputCallback = onInput;
  }
  if (editor) {
    return editor;
  }
  if (mountPromise) {
    pendingMountValue = initialValue || "";
    return mountPromise;
  }

  pendingMountValue = initialValue || "";
  const mountedTheme = currentTheme;
  mountPromise = (async () => {
    await loadEditorScript();
    const hostEl = document.getElementById("sfEditorHost");
    if (!hostEl) {
      throw new Error("缺少编辑器容器 #sfEditorHost");
    }
    if (typeof onModeSwitch === "function") {
      hostEl.addEventListener("click", (evt) => {
        const btn = evt.target && typeof evt.target.closest === "function"
          ? evt.target.closest("[data-type='ir'], [data-type='wysiwyg'], [data-type='sv']")
          : null;
        if (btn) {
          setTimeout(() => onModeSwitch(), 0);
        }
      });
    }

    return new Promise((resolve, reject) => {
      try {
        const dark = currentTheme === "dark";
        const instance = new window.Vditor("sfEditorHost", {
          mode: "ir",
          cdn: CDN,
          value: "",
          lang: "zh_CN",
          icon: "material",
          theme: dark ? "dark" : "classic",
          height: "100%",
          cache: { enable: false },
          counter: { enable: true },
          upload: {
            accept: "image/*",
            handler: (files) => {
              handleImageFiles(files);
              return null;
            },
          },
          toolbar: [
            "headings",
            "bold",
            "italic",
            "strike",
            "|",
            "list",
            "ordered-list",
            "check",
            "quote",
            "|",
            "code",
            "inline-code",
            "link",
            "table",
            "|",
            "edit-mode",
            "undo",
            "redo",
          ],
          preview: {
            theme: { current: dark ? "dark" : "light" },
            hljs: { style: dark ? "github-dark" : "github", lineNumber: true },
          },
          input: (value) => {
            const text = typeof value === "string" ? value : getEditorValue();
            if (!suppressInput) {
              cachedInputValue = typeof text === "string" ? text : null;
              queueChange();
            }
            if (onInputCallback) {
              onInputCallback(text);
            }
          },
          after: () => {
            const tok = ++suppressToken;
            suppressInput = true;
            const valueToSet = pendingMountValue !== null ? pendingMountValue : (initialValue || "");
            pendingMountValue = null;
            instance.setValue(valueToSet);
            if (currentTheme !== mountedTheme) {
              const nowDark = currentTheme === "dark";
              try {
                instance.setTheme(nowDark ? "dark" : "classic", nowDark ? "dark" : "light", nowDark ? "github-dark" : "github");
              } catch {
                // 忽略切主题瞬态异常
              }
            }
            setTimeout(() => {
              if (tok === suppressToken) {
                suppressInput = false;
              }
              editor = instance;
              refreshFocus();
              resolve(instance);
            }, 0);
          },
        });
      } catch (err) {
        reject(err);
      }
    });
  })();

  try {
    return await mountPromise;
  } finally {
    mountPromise = null;
  }
}

export function setEditorValue(text) {
  cancelPendingChange();
  if (!editor) {
    if (mountPromise) {
      pendingMountValue = text || "";
    }
    return;
  }
  const tok = ++suppressToken;
  suppressInput = true;
  cachedInputValue = null;
  editor.setValue(text || "");
  setTimeout(() => {
    if (tok === suppressToken) {
      suppressInput = false;
    }
  }, 0);
}

export function insertEditorMarkdown(markdown) {
  if (!editor || !markdown) {
    return;
  }
  cachedInputValue = null;
  if (typeof editor.insertValue === "function") {
    editor.insertValue(markdown, true);
  }
  flushChange(true);
}

export function getEditorValue() {
  if (!editor) {
    return null;
  }
  try {
    return editor.getValue();
  } catch {
    return "";
  }
}

export function setEditorTheme(theme) {
  currentTheme = theme;
  if (!editor) {
    return;
  }
  const dark = theme === "dark";
  try {
    editor.setTheme(dark ? "dark" : "classic", dark ? "dark" : "light", dark ? "github-dark" : "github");
  } catch (err) {
    post("error", String(err));
  }
}

export function focusEditorSurface() {
  const host = getEditorEditableHost();
  if (host) {
    try {
      host.focus({ preventScroll: true });
    } catch {
      // 忽略焦点异常
    }
  }
}

export function setFocusMode(on) {
  focusEnabled = Boolean(on);
  document.body.classList.toggle("sf-focus", focusEnabled);
  refreshFocus();
}

export function refreshFocus() {
  if (!focusEnabled || !editor) {
    return;
  }
  const host = getEditorEditableHost();
  if (!host) {
    return;
  }
  const sel = window.getSelection ? window.getSelection() : null;
  let node = sel && sel.anchorNode ? sel.anchorNode : null;
  let active = null;
  while (node && node !== host) {
    if (node.parentNode === host) {
      active = node;
      break;
    }
    node = node.parentNode;
  }
  const kids = host.children;
  for (let i = 0; i < kids.length; i++) {
    kids[i].classList.toggle("sf-dim", kids[i] !== active);
  }
}

export function queueChange() {
  changePending = true;
  if (changeTimer) {
    return;
  }
  changeTimer = setTimeout(() => flushChange(false), 140);
}

export function flushChange(force = false) {
  if (changeTimer) {
    clearTimeout(changeTimer);
    changeTimer = null;
  }
  if ((!changePending && !force) || !editor) {
    return;
  }
  changePending = false;
  const cached = !force ? cachedInputValue : null;
  cachedInputValue = null;
  post("change", cached !== null ? cached : (getEditorValue() ?? ""));
}

export function cancelPendingChange() {
  if (changeTimer) {
    clearTimeout(changeTimer);
    changeTimer = null;
  }
  changePending = false;
  cachedInputValue = null;
}

function handleImageFiles(files) {
  if (!files || !files.length || typeof FileReader !== "function") {
    return;
  }
  for (let i = 0; i < files.length; i++) {
    const file = files[i];
    if (!file) {
      continue;
    }
    if (file.type && !file.type.startsWith("image/")) {
      continue;
    }
    if (file.size > 20 * 1024 * 1024) {
      post("error", "粘贴的图片超过 20 MB 上限，未插入。");
      continue;
    }
    const reader = new FileReader();
    reader.onload = () => {
      const res = String(reader.result || "");
      const comma = res.indexOf(",");
      const b64 = comma >= 0 ? res.slice(comma + 1) : res;
      if (!b64) {
        return;
      }
      post(
        "pasteImage",
        JSON.stringify({
          name: file.name || "image.png",
          data: b64,
        })
      );
    };
    reader.readAsDataURL(file);
  }
}
