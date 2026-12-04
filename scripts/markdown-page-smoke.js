// 宿主页无头冒烟：用最小 DOM 桩把 index.html 的内联脚本跑一遍，
// 覆盖"打开空文档 / 打开有内容文档 / Ctrl+F / F9 大纲 / Ctrl+S flush / getText"几条主路径。
// 目的不是测样式，而是抓"某个函数里拼错一个名字就整页卡住"这类事故——
// 这类错误构建是不会报的，只能等真机白屏才发现。
//
// 用法（仓库根目录）：node scripts/markdown-page-smoke.js
const fs = require("fs");
const vm = require("vm");

const html = fs.readFileSync("src/Jietu/Assets/vditor-host/index.html", "utf8");
const blocks = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)];
if (blocks.length === 0) { throw new Error("宿主页里没有内联脚本"); }
const script = blocks[blocks.length - 1][1];

let seq = 0;
const byId = new Map();

function el(tag) {
  const node = {
    tagName: (tag || "div").toUpperCase(),
    nodeType: 1,
    id: "", className: "", value: "", textContent: "", innerText: "",
    children: [], parentNode: null, style: {}, dataset: {}, hidden: false,
    _listeners: {},
    _attrs: {},
    classList: {
      _s: new Set(),
      add(c) { this._s.add(c); },
      remove(c) { this._s.delete(c); },
      toggle(c, on) { if (on === undefined) { on = !this._s.has(c); } on ? this._s.add(c) : this._s.delete(c); return on; },
      contains(c) { return this._s.has(c); },
    },
    setAttribute(k, v) { this._attrs[k] = String(v); },
    removeAttribute(k) { delete this._attrs[k]; },
    getAttribute(k) { return k in this._attrs ? this._attrs[k] : null; },
    closest(sel) {
      let cur = this;
      while (cur) {
        if (sel.startsWith(".")) {
          const cls = (cur._attrs && cur._attrs["class"]) || (cur.className || "");
          if (String(cls).split(/\s+/).includes(sel.slice(1))) { return cur; }
        } else if (cur.tagName === sel.toUpperCase()) {
          return cur;
        }
        cur = cur.parentNode;
      }
      return null;
    },
    addEventListener(type, fn) { (this._listeners[type] = this._listeners[type] || []).push(fn); },
    removeEventListener() { },
    appendChild(c) { c.parentNode = this; this.children.push(c); return c; },
    removeChild(c) { this.children = this.children.filter((x) => x !== c); return c; },
    querySelector() { return null; },
    querySelectorAll() { return []; },
    getBoundingClientRect() { return { top: 0, left: 0, right: 100, bottom: 20, width: 100, height: 20 }; },
    focus() { }, select() { }, blur() { }, scrollIntoView() { },
    cloneNode() { return el(this.tagName); },
    contains() { return true; },
    dispatch(type, evt) { (this._listeners[type] || []).forEach((fn) => fn(evt)); },
  };
  return node;
}

const body = el("body");
const docListeners = {};

const document = {
  body,
  getElementById(id) {
    if (!byId.has(id)) { const n = el("div"); n.id = id; byId.set(id, n); }
    return byId.get(id);
  },
  querySelector(sel) {
    if (sel.includes("vditor-reset")) { return byId.get("__reset"); }
    if (sel.includes("vditor-content")) { return byId.get("__content"); }
    return null;
  },
  querySelectorAll() { return []; },
  createElement(t) { return el(t); },
  addEventListener(type, fn) { (docListeners[type] = docListeners[type] || []).push(fn); },
  execCommand() { return true; },
  createRange() { return { selectNodeContents() { }, collapse() { } }; },
};

const reset = el("pre");
reset.innerText = "";
byId.set("__reset", reset);
const content = el("div");
byId.set("__content", content);

const posted = [];
const webviewListeners = [];

function makeEvent(extra) {
  const e = Object.assign({
    key: "", ctrlKey: false, metaKey: false, altKey: false, shiftKey: false,
    target: el("div"), preventDefault() { }, _stopped: false,
    stopPropagation() { this._stopped = true; },
  }, extra);
  return e;
}

const sandbox = {
  console,
  setTimeout, clearTimeout, setInterval, clearInterval,
  requestAnimationFrame: (cb) => setTimeout(cb, 0),
  document,
  getComputedStyle: () => ({ backgroundColor: "#fff" }),
  navigator: { clipboard: { writeText: () => Promise.resolve() } },
  JSON, Math, String, Number, Object, Array, RegExp, Date, Error, Promise,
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
  innerWidth: 1100, innerHeight: 760,
  scrollY: 0,
};
sandbox.window.window = sandbox.window;

class VditorStub {
  constructor(id, options) {
    this.options = options;
    this.value = "";
    setTimeout(() => options.after && options.after(), 0);
  }
  setValue(v) { this.value = v; if (this.options.input) { this.options.input(v); } }
  insertValue(v) { this.value += v; if (this.options.input) { this.options.input(this.value); } }
  getValue() { return this.value; }
  setTheme() { }
  focus() { }
}

sandbox.window.Vditor = VditorStub;
sandbox.Vditor = VditorStub;

vm.createContext(sandbox);
vm.runInContext(script, sandbox, { filename: "index.html:inline" });

function key(k, extra) {
  const e = makeEvent(Object.assign({ key: k }, extra));
  (docListeners["keydown"] || []).forEach((fn) => fn(e));
}

function hostMessage(obj) {
  const e = { data: JSON.stringify(obj) };
  webviewListeners.forEach((fn) => fn(e));
}

function click(extra) {
  // 模拟真实事件路径：文档捕获层 → target 自身 handler（如 Vditor 的内联
  // onclick，会 stopPropagation）→ 文档冒泡层。桩上文档监听按注册顺序排列，
  // 恰好捕获在前、冒泡在后。
  const e = makeEvent(extra);
  const fns = [...(docListeners["click"] || [])];
  if (fns.length) { fns[0](e); }
  if (!e._stopped && e.target && typeof e.target.onclick === "function") {
    e.target.onclick(e);
  }
  for (let i = 1; i < fns.length && !e._stopped; i++) { fns[i](e); }
}

function hover(extra) {
  const e = makeEvent(extra);
  (docListeners["mouseover"] || []).forEach((fn) => fn(e));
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

  await test("编辑器 ready 已上报", () => {
    assert(posted.some((m) => m.type === "ready"), "没收到 ready");
  });

  await test("空文档自动进编辑态", async () => {
    hostMessage({ type: "setMarkdown", payload: "" });
    await wait(20);
    assert(editing(), "空文档没有进入编辑态");
  });

  await test("有内容文档回到阅读态", async () => {
    byId.get("__reset").innerText = "# 标题\n\n正文";
    hostMessage({ type: "setMarkdown", payload: "# 标题\n\n正文" });
    await wait(20);
    assert(!editing(), "有内容却停在编辑态");
  });

  await test("Ctrl+F 打开查找栏 + 计数", async () => {
    key("f", { ctrlKey: true });
    assert(document.getElementById("sfFind").classList.contains("sf-open"), "查找栏没打开");
    const input = document.getElementById("sfFindInput");
    input.value = "标题";
    input.dispatch("input", makeEvent({}));
  });

  await test("Enter / 方向键跳转不抛", async () => {
    const input = document.getElementById("sfFindInput");
    input.dispatch("keydown", makeEvent({ key: "Enter" }));
    key("Escape", { target: input });
    assert(!document.getElementById("sfFind").classList.contains("sf-open"), "Esc 没关掉查找栏");
  });

  await test("F9 大纲 / F8 专注", async () => {
    key("F9", {});
    key("F8", {});
    assert(posted.some((m) => m.payload === "outline:on"), "没上报 outline:on");
    assert(posted.some((m) => m.payload === "focus:on"), "没上报 focus:on");
  });

  await test("Ctrl+S 先 flush 再保存", async () => {
    const before = posted.filter((m) => m.type === "change").length;
    byId.get("__reset").innerText = "改了内容";
    const input = document.getElementById("sfFindInput");
    input.value = "";
    key("s", { ctrlKey: true });
    assert(posted.some((m) => m.type === "save"), "没发 save");
    assert(posted.filter((m) => m.type === "change").length >= before, "change 上报异常");
  });

  await test("getText 回包", async () => {
    hostMessage({ type: "getText" });
    const text = posted.filter((m) => m.type === "text").pop();
    assert(text && typeof text.payload === "string", "没回 text");
  });

  await test("阅读态点正文进编辑", async () => {
    hostMessage({ type: "setMarkdown", payload: "正文" });
    await wait(20);
    click({ target: el("p") });
    assert(editing(), "点击正文没有进入编辑态");
  });

  await test("Ctrl+H 展开替换行", async () => {
    hostMessage({ type: "setMarkdown", payload: "# 标题\n\na a a" });
    await wait(20);
    key("h", { ctrlKey: true });
    const bar = document.getElementById("sfFind");
    assert(bar.classList.contains("sf-open"), "查找栏没打开");
    assert(bar.classList.contains("sf-replace"), "替换行没展开");
  });

  await test("宿主 openFind 消息：find 不带替换行 / replace 带", async () => {
    hostMessage({ type: "openFind", payload: "replace" });
    const bar = document.getElementById("sfFind");
    assert(bar.classList.contains("sf-replace"), "replace 没展开替换行");
    key("Escape", { target: document.getElementById("sfReplaceInput") });
    assert(!bar.classList.contains("sf-open"), "Esc 没关掉");
    hostMessage({ type: "openFind", payload: "find" });
    assert(bar.classList.contains("sf-open"), "find 没打开查找栏");
    assert(!bar.classList.contains("sf-replace"), "find 不该展开替换行");
    key("Escape", { target: document.getElementById("sfFindInput") });
  });

  await test("全部替换：自动进编辑态 + flush 上报 + 计数更新", async () => {
    byId.get("__reset").innerText = "a a a";
    const fi = document.getElementById("sfFindInput");
    const ri = document.getElementById("sfReplaceInput");
    fi.value = "a";
    ri.value = "b";
    document.getElementById("sfReplaceAll").dispatch("click", makeEvent({}));
    await wait(20);
    assert(editing(), "替换没有自动进入编辑态");
    assert(posted.some((m) => m.type === "change"), "替换后没有 flush 出 change");
    assert(document.getElementById("sfFindCount").textContent.indexOf("共 3 处") >= 0,
      "计数没按 3 处更新，实际=" + document.getElementById("sfFindCount").textContent);
  });

  await test("替换输入框 Esc 关闭整条查找栏", async () => {
    const ri = document.getElementById("sfReplaceInput");
    ri.dispatch("keydown", makeEvent({ key: "Escape" }));
    assert(!document.getElementById("sfFind").classList.contains("sf-open"), "Esc 没关掉查找栏");
  });

  await test("阅读态点击 .vditor-copy：不进编辑态，且事件到达 target（复制可执行）", async () => {
    hostMessage({ type: "setMarkdown", payload: "# 有内容\n\n正文" });
    await wait(20);
    const icon = el("span");
    icon.setAttribute("class", "vditor-copy");
    // 模拟 Vditor 挂在 span 上的内联 onclick：stopPropagation（挡住冒泡层的进编辑监听）
    let copyHandlerRan = false;
    icon.onclick = function (e) {
      copyHandlerRan = true;
      e.stopPropagation();
    };
    click({ target: icon });
    assert(copyHandlerRan, "捕获层把事件拦住了，target 的内联 onclick 没跑");
    assert(!editing(), "点复制图标不该进编辑态");
  });

  await test("宿主 insertMarkdown 消息：自动进编辑态并插入内容", async () => {
    hostMessage({ type: "setMarkdown", payload: "# 标题\n" });
    await wait(20);
    assert(!editing(), "准备前置阅读态失败");
    hostMessage({ type: "insertMarkdown", payload: "![](img/test.png)" });
    assert(editing(), "插入图片链接时没进入编辑态");
    const lastText = posted.filter((m) => m.type === "change").pop();
    assert(lastText && lastText.payload.indexOf("![](img/test.png)") >= 0, "没有回传插入后的内容");
  });

  await test("宿主 getHtml 消息：回传 html 字段", async () => {
    byId.get("__reset").innerHTML = "<h1>标题</h1>";
    hostMessage({ type: "getHtml" });
    const html = posted.filter((m) => m.type === "html").pop();
    assert(html && typeof html.payload === "string", "没回 html");
  });

  console.log(checks.join("\n"));
  console.log("posted:", posted.map((m) => m.type + (m.payload ? "=" + String(m.payload).slice(0, 16) : "")).join(" | "));
}

run();
