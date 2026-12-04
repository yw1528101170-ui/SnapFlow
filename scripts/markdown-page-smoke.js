// 宿主页无头冒烟：用最小 DOM 桩把 vditor-host/js/*.js 模块跑一遍，
// 覆盖"Reader-First 默认只读 / 空文档进编辑 / Ctrl+E 懒加载编辑器 / Ctrl+F 查找 / Ctrl+H 替换 /
//  F9 大纲 / F8 专注 / Ctrl+S flush / getText & getHtml / 只读大文档锁定 / 锚点与灯箱"。
//
// 用法（仓库根目录）：node scripts/markdown-page-smoke.js
const fs = require("fs");
const path = require("path");
const vm = require("vm");

const hostDir = path.resolve("src/Jietu/Assets/vditor-host");
const jsDir = path.join(hostDir, "js");
const html = fs.readFileSync(path.join(hostDir, "index.html"), "utf8");
if (!html.includes('./js/main.js')) {
  throw new Error("index.html 未引用 ./js/main.js");
}

const byId = new Map();

function el(tag) {
  const node = {
    tagName: (tag || "div").toUpperCase(),
    nodeType: 1,
    id: "",
    className: "",
    value: "",
    textContent: "",
    innerText: "",
    innerHTML: "",
    outerHTML: "",
    src: "",
    alt: "",
    disabled: false,
    hidden: false,
    open: false,
    scrollTop: 0,
    scrollHeight: 1200,
    clientHeight: 600,
    children: [],
    parentNode: null,
    parentElement: null,
    style: {
      setProperty(k, v) { this[k] = v; },
    },
    dataset: {},
    _listeners: {},
    _attrs: {},
    classList: {
      _s: new Set(),
      add(c) { this._s.add(c); },
      remove(c) { this._s.delete(c); },
      toggle(c, on) {
        if (on === undefined) { on = !this._s.has(c); }
        on ? this._s.add(c) : this._s.delete(c);
        return on;
      },
      contains(c) { return this._s.has(c); },
    },
    setAttribute(k, v) { this._attrs[k] = String(v); },
    removeAttribute(k) { delete this._attrs[k]; },
    getAttribute(k) { return k in this._attrs ? this._attrs[k] : null; },
    closest(sel) {
      let cur = this;
      while (cur) {
        if (sel.startsWith("#")) {
          if (cur.id === sel.slice(1)) { return cur; }
        } else if (sel.startsWith(".")) {
          const cls = (cur._attrs && cur._attrs["class"]) || cur.className || "";
          if (String(cls).split(/\s+/).includes(sel.slice(1)) || cur.classList.contains(sel.slice(1))) {
            return cur;
          }
        } else if (cur.tagName === sel.toUpperCase()) {
          return cur;
        }
        cur = cur.parentNode;
      }
      return null;
    },
    addEventListener(type, fn) { (this._listeners[type] = this._listeners[type] || []).push(fn); },
    removeEventListener() { },
    appendChild(c) {
      c.parentNode = this;
      c.parentElement = this;
      this.children.push(c);
      return c;
    },
    removeChild(c) {
      this.children = this.children.filter((x) => x !== c);
      return c;
    },
    insertBefore(newNode, refNode) {
      const idx = this.children.indexOf(refNode);
      newNode.parentNode = this;
      newNode.parentElement = this;
      if (idx >= 0) { this.children.splice(idx, 0, newNode); }
      else { this.children.push(newNode); }
      return newNode;
    },
    querySelector(sel) {
      if (sel === "code") { return null; }
      return null;
    },
    querySelectorAll() { return []; },
    getBoundingClientRect() { return { top: 0, left: 0, right: 100, bottom: 20, width: 100, height: 20 }; },
    focus() { },
    select() { },
    blur() { },
    scrollIntoView() { },
    scrollTo(opts) { if (opts && typeof opts.top === "number") { this.scrollTop = opts.top; } },
    showModal() { this.open = true; },
    close() { this.open = false; this.dispatch("close", {}); },
    cloneNode() {
      const c = el(this.tagName);
      c.innerHTML = this.innerHTML;
      c.textContent = this.textContent;
      return c;
    },
    contains(other) {
      let cur = other;
      while (cur) {
        if (cur === this) { return true; }
        cur = cur.parentNode;
      }
      return false;
    },
    dispatch(type, evt) { (this._listeners[type] || []).forEach((fn) => fn(evt)); },
  };
  return node;
}

const documentElement = el("html");
const body = el("body");
const head = el("head");
const docListeners = {};

const readerEl = el("article");
readerEl.id = "sfReader";
const readerScrollEl = el("div");
readerScrollEl.id = "sfReaderScroll";
readerScrollEl.appendChild(readerEl);
byId.set("sfReader", readerEl);
byId.set("sfReaderScroll", readerScrollEl);

const editorResetEl = el("pre");
editorResetEl.className = "vditor-reset";
const editorIrEl = el("div");
editorIrEl.className = "vditor-ir";
editorIrEl.appendChild(editorResetEl);
const editorHostEl = el("div");
editorHostEl.id = "sfEditorHost";
editorHostEl.hidden = true;
editorHostEl.appendChild(editorIrEl);
byId.set("sfEditorHost", editorHostEl);
byId.set("__editorReset", editorResetEl);

const docObj = {
  documentElement,
  body,
  head,
  getElementById(id) {
    if (!byId.has(id)) {
      const n = el(id === "sfLightbox" ? "dialog" : "div");
      n.id = id;
      byId.set(id, n);
    }
    return byId.get(id);
  },
  querySelector(sel) {
    if (sel.includes("#sfEditorHost") && sel.includes("vditor-reset")) { return editorResetEl; }
    if (sel.includes("#sfEditorHost") && sel.includes("vditor-ir")) { return editorIrEl; }
    if (sel.includes("sfReader")) { return readerEl; }
    return null;
  },
  querySelectorAll() { return []; },
  createElement(t) { return el(t); },
  createTreeWalker() { return { nextNode: () => null }; },
  addEventListener(type, fn) { (docListeners[type] = docListeners[type] || []).push(fn); },
  execCommand() { return true; },
  createRange() {
    return {
      startContainer: null,
      setStart() { },
      setEnd() { },
      selectNodeContents() { },
      collapse() { },
    };
  },
};

const posted = [];
const webviewListeners = [];

function makeEvent(extra) {
  return Object.assign({
    key: "",
    ctrlKey: false,
    metaKey: false,
    altKey: false,
    shiftKey: false,
    isComposing: false,
    keyCode: 0,
    target: el("div"),
    preventDefault() { },
    _stopped: false,
    stopPropagation() { this._stopped = true; },
  }, extra);
}

const sandbox = {
  console,
  setTimeout,
  clearTimeout,
  setInterval,
  clearInterval,
  requestAnimationFrame: (cb) => setTimeout(cb, 0),
  document: docObj,
  NodeFilter: { SHOW_TEXT: 4 },
  CSS: { highlights: new Map() },
  Highlight: class Highlight { constructor(...args) { this.ranges = args; this.priority = 0; } },
  Range: class RangeStub {},
  getComputedStyle: () => ({ backgroundColor: "#fff" }),
  navigator: { clipboard: { writeText: () => Promise.resolve() } },
  JSON,
  Math,
  String,
  Number,
  Boolean,
  Object,
  Array,
  RegExp,
  Date,
  Error,
  Promise,
  Map,
  Set,
  decodeURIComponent,
};

sandbox.window = {
  chrome: {
    webview: {
      postMessage(raw) { posted.push(JSON.parse(raw)); },
      addEventListener(_t, fn) { webviewListeners.push(fn); },
    },
  },
  addEventListener() { },
  getSelection: () => ({ toString: () => "", anchorNode: null, removeAllRanges() { }, addRange() { } }),
  find: () => true,
  innerWidth: 1100,
  innerHeight: 760,
  scrollY: 0,
};

let previewCalls = 0;
class VditorStub {
  constructor(id, options) {
    this.options = options;
    this.value = "";
    setTimeout(() => options.after && options.after(), 0);
  }
  setValue(v) {
    this.value = v;
    editorResetEl.innerText = v;
    editorResetEl.textContent = v;
    if (this.options.input) { this.options.input(v); }
  }
  insertValue(v) {
    this.value += v;
    editorResetEl.innerText = this.value;
    editorResetEl.textContent = this.value;
    if (this.options.input) { this.options.input(this.value); }
  }
  getValue() { return this.value; }
  setTheme() { }
  focus() { }
}
VditorStub.preview = function (targetEl, md, options) {
  previewCalls++;
  targetEl.innerHTML = "<p>" + md + "</p>";
  targetEl.innerText = md;
  if (options && typeof options.after === "function") {
    options.after();
  }
};
VditorStub.setContentTheme = () => {};
VditorStub.setCodeTheme = () => {};

sandbox.window.Vditor = VditorStub;
sandbox.Vditor = VditorStub;
sandbox.window.window = sandbox.window;

vm.createContext(sandbox);

// 将 ES Module 转译并在同一隔离 VM 上下文中递归加载
const moduleCache = new Map();
function loadEsModule(relPath) {
  const fullPath = path.resolve(jsDir, relPath);
  if (moduleCache.has(fullPath)) {
    return moduleCache.get(fullPath);
  }
  const exportsObj = {};
  moduleCache.set(fullPath, exportsObj);

  let code = fs.readFileSync(fullPath, "utf8");
  // import { a, b } from "./x.js";
  code = code.replace(/import\s*\{([\s\S]*?)\}\s*from\s*["'](\.[^"']+)["']\s*;/g, (_, specs, mod) => {
    const clean = specs.replace(/\s+as\s+/g, ": ");
    return `const {${clean}} = __requireModule("${mod}");`;
  });
  // export async function / export function
  const exportedNames = [];
  code = code.replace(/export\s+async\s+function\s+([A-Za-z0-9_$]+)/g, (_, name) => {
    exportedNames.push(name);
    return `async function ${name}`;
  });
  code = code.replace(/export\s+function\s+([A-Za-z0-9_$]+)/g, (_, name) => {
    exportedNames.push(name);
    return `function ${name}`;
  });
  code = code.replace(/export\s+const\s+([A-Za-z0-9_$]+)/g, (_, name) => {
    exportedNames.push(name);
    return `const ${name}`;
  });

  const exportAssign = exportedNames.map((n) => `__exports.${n} = ${n};`).join("\n");
  const wrapped = `(function(__exports, __requireModule) {\n${code}\n${exportAssign}\n})`;

  const fn = vm.runInContext(wrapped, sandbox, { filename: fullPath });
  const localRequire = (spec) => {
    const resolved = path.relative(jsDir, path.resolve(path.dirname(fullPath), spec));
    return loadEsModule(resolved);
  };
  fn(exportsObj, localRequire);
  return exportsObj;
}

loadEsModule("main.js");

function key(k, extra) {
  const e = makeEvent(Object.assign({ key: k }, extra));
  (docListeners["keydown"] || []).forEach((fn) => fn(e));
}

function hostMessage(obj) {
  const e = { data: JSON.stringify(obj) };
  webviewListeners.forEach((fn) => fn(e));
}

function click(extra) {
  const e = makeEvent(extra);
  (docListeners["click"] || []).forEach((fn) => fn(e));
}

const checks = [];
async function run() {
  const wait = (ms) => new Promise((r) => setTimeout(r, ms));
  const test = async (name, fn) => {
    try { await fn(); checks.push("PASS " + name); }
    catch (e) { checks.push("FAIL " + name + " :: " + (e && e.message)); process.exitCode = 1; }
  };
  const assert = (cond, msg) => { if (!cond) { throw new Error(msg); } };
  const editing = () => body.classList.contains("sf-editing");

  await wait(30);

  await test("编辑器 ready 已上报且初始处于阅读态", () => {
    assert(posted.some((m) => m.type === "ready"), "没收到 ready");
    assert(!editing(), "初始不应处于编辑态");
  });

  await test("空文档自动进编辑态", async () => {
    hostMessage({ type: "setMarkdown", payload: "" });
    await wait(30);
    assert(editing(), "空文档没有进入编辑态");
  });

  await test("有内容文档回到纯净阅读态并走 Vditor.preview", async () => {
    const beforePreview = previewCalls;
    hostMessage({ type: "setMarkdown", payload: "# 标题\n\n正文段落" });
    await wait(30);
    assert(!editing(), "有内容却停在编辑态");
    assert(previewCalls > beforePreview, "未调用 Vditor.preview 渲染阅读态");
  });

  await test("Reader-First：阅读态单击正文不会误进编辑态", async () => {
    const p = el("p");
    readerEl.appendChild(p);
    click({ target: p });
    await wait(10);
    assert(!editing(), "单击阅读正文不应自动进编辑态");
  });

  await test("Ctrl+E 显式切换编辑态 / Esc 退回阅读态", async () => {
    key("e", { ctrlKey: true });
    await wait(30);
    assert(editing(), "Ctrl+E 未进入编辑态");
    key("Escape", {});
    await wait(30);
    assert(!editing(), "Esc 未退回阅读态");
  });

  await test("IME 组词期间按 Esc 不会误退编辑态", async () => {
    key("e", { ctrlKey: true });
    await wait(30);
    assert(editing(), "准备编辑态失败");
    key("Escape", { isComposing: true });
    await wait(10);
    assert(editing(), "IME 组词按 Esc 不应退出编辑态");
    key("Escape", {});
    await wait(30);
  });

  await test("Ctrl+F 打开查找栏 + 精确计数 + Esc 关闭", async () => {
    key("f", { ctrlKey: true });
    const bar = docObj.getElementById("sfFind");
    assert(bar.classList.contains("sf-open"), "查找栏没打开");
    const input = docObj.getElementById("sfFindInput");
    input.value = "标题";
    input.dispatch("input", makeEvent({}));
    assert(docObj.getElementById("sfFindCount").textContent === "1 / 1",
      "计数应为 1 / 1，实际=" + docObj.getElementById("sfFindCount").textContent);
    input.dispatch("keydown", makeEvent({ key: "Enter" }));
    key("Escape", { target: input });
    assert(!bar.classList.contains("sf-open"), "Esc 没关掉查找栏");
  });

  await test("F9 大纲 / F8 专注", () => {
    key("F9", {});
    key("F8", {});
    assert(posted.some((m) => m.payload === "outline:on"), "没上报 outline:on");
    assert(posted.some((m) => m.payload === "focus:on"), "没上报 focus:on");
  });

  await test("Ctrl+S 先 flush 再保存", async () => {
    hostMessage({ type: "setEditing", payload: "on" });
    await wait(30);
    const before = posted.filter((m) => m.type === "change").length;
    key("s", { ctrlKey: true });
    assert(posted.some((m) => m.type === "save"), "没发 save");
    assert(posted.filter((m) => m.type === "change").length >= before, "change 上报异常");
    hostMessage({ type: "setEditing", payload: "off" });
    await wait(30);
  });

  await test("getText & getHtml 回包", async () => {
    hostMessage({ type: "getText" });
    hostMessage({ type: "getHtml" });
    const text = posted.filter((m) => m.type === "text").pop();
    const htmlMsg = posted.filter((m) => m.type === "html").pop();
    assert(text && typeof text.payload === "string", "没回 text");
    assert(htmlMsg && typeof htmlMsg.payload === "string", "没回 html");
  });

  await test("Ctrl+H 与全部替换：自动进编辑态 + flush 上报", async () => {
    hostMessage({ type: "setMarkdown", payload: "# 标题\n\na a a" });
    await wait(30);
    key("h", { ctrlKey: true });
    const bar = docObj.getElementById("sfFind");
    assert(bar.classList.contains("sf-open") && bar.classList.contains("sf-replace"), "Ctrl+H 未展开替换行");
    const fi = docObj.getElementById("sfFindInput");
    const ri = docObj.getElementById("sfReplaceInput");
    fi.value = "a";
    ri.value = "b";
    docObj.getElementById("sfReplaceAll").dispatch("click", makeEvent({}));
    await wait(30);
    assert(editing(), "替换没有自动进入编辑态");
    assert(posted.some((m) => m.type === "change"), "替换后没有 flush 出 change");
    key("Escape", { target: ri });
  });

  await test("只读大文档（loadDocument readOnly:true）锁定编辑态", async () => {
    hostMessage({ type: "loadDocument", payload: JSON.stringify({ text: "# 大文档", readOnly: true }) });
    await wait(30);
    assert(!editing(), "只读文档不应处于编辑态");
    key("e", { ctrlKey: true });
    await wait(20);
    assert(!editing(), "只读文档按 Ctrl+E 不应进入编辑态");
  });

  await test("宿主 insertMarkdown 消息：自动进编辑态并插入内容", async () => {
    hostMessage({ type: "setMarkdown", payload: "# 标题\n" });
    await wait(30);
    hostMessage({ type: "insertMarkdown", payload: "![](img/test.png)" });
    await wait(30);
    assert(editing(), "插入图片链接时没进入编辑态");
    const lastText = posted.filter((m) => m.type === "change").pop();
    assert(lastText && lastText.payload.indexOf("![](img/test.png)") >= 0, "没有回传插入后的内容");
  });

  await test("阅读态点击图片打开原生 <dialog> 灯箱", async () => {
    hostMessage({ type: "setMarkdown", payload: "![pic](img/a.png)" });
    await wait(30);
    const img = el("img");
    img.src = "https://snapflow.local/vditor-host/img/a.png";
    readerEl.appendChild(img);
    click({ target: img });
    const dlg = docObj.getElementById("sfLightbox");
    assert(dlg.open === true, "点击阅读态图片未打开灯箱");
    dlg.close();
    assert(dlg.open === false, "关闭灯箱失败");
  });

  await test("分隔线与普通文本不被误判为 YAML Front Matter", async () => {
    const body = "---\n这里是一段普通正文段落，不是 YAML。\n\nNote: 示例说明\n---\n\n正文结尾";
    hostMessage({ type: "setMarkdown", payload: body });
    await wait(30);
    hostMessage({ type: "getText" });
    const textMsg = posted.filter((m) => m.type === "text").pop();
    assert(textMsg && textMsg.payload.indexOf("普通正文段落") >= 0, "正文分隔线内容被误删");
  });

  console.log(checks.join("\n"));
  console.log("posted:", posted.map((m) => m.type + (m.payload ? "=" + String(m.payload).slice(0, 16) : "")).join(" | "));
}

run();
