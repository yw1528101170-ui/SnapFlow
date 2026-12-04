import { CDN } from "./bridge.js";
import { renderFrontMatter, splitFrontMatter } from "./frontmatter.js";

const DIAGRAM_LANGS = new Set([
  "mermaid",
  "echarts",
  "mindmap",
  "flowchart",
  "abc",
  "plantuml",
  "graphviz",
  "wavedrom",
  "smiles",
  "markmap",
]);

let renderSeq = 0;

export function getReaderContainer() {
  return document.getElementById("sfReader");
}

export function getReaderScroller() {
  return document.getElementById("sfReaderScroll");
}

export async function renderReader(markdown, { theme = "light", onRendered } = {}) {
  const article = getReaderContainer();
  const fmHost = document.getElementById("sfFrontMatter");
  if (!article) {
    return;
  }

  const token = ++renderSeq;
  const { entries, body } = splitFrontMatter(markdown || "");
  renderFrontMatter(fmHost, entries);

  if (!body.trim()) {
    article.textContent = "";
    if (onRendered) {
      onRendered();
    }
    return;
  }

  const dark = theme === "dark";
  const vditor = window.Vditor;
  if (vditor && typeof vditor.preview === "function") {
    await new Promise((resolve) => {
      let settled = false;
      const finish = () => {
        if (settled) {
          return;
        }
        settled = true;
        if (token === renderSeq) {
          enhanceRenderedDom(article);
          if (onRendered) {
            onRendered();
          }
        }
        resolve();
      };

      try {
        const ret = vditor.preview(article, body, {
          cdn: CDN,
          mode: dark ? "dark" : "light",
          lang: "zh_CN",
          icon: "material",
          anchor: 0,
          theme: {
            current: dark ? "dark" : "light",
            path: CDN + "/dist/css/content-theme",
          },
          hljs: {
            enable: true,
            lineNumber: true,
            style: dark ? "github-dark" : "github",
          },
          markdown: {
            autoSpace: false,
            callout: true,
            footnotes: true,
            mark: true,
            toc: true,
          },
          after: finish,
        });
        if (ret && typeof ret.then === "function") {
          ret.then(finish, finish);
        } else {
          setTimeout(finish, 0);
        }
      } catch {
        article.textContent = body;
        finish();
      }
    });
    return;
  }

  // 兜底（无 Vditor.preview 时纯文本安全展示）
  article.textContent = body;
  if (onRendered) {
    onRendered();
  }
}

export function applyReaderTheme(theme) {
  const dark = theme === "dark";
  const vditor = window.Vditor;
  if (!vditor) {
    return;
  }
  try {
    if (typeof vditor.setContentTheme === "function") {
      vditor.setContentTheme(dark ? "dark" : "light", CDN + "/dist/css/content-theme");
    }
    if (typeof vditor.setCodeTheme === "function") {
      vditor.setCodeTheme(dark ? "github-dark" : "github", CDN);
    }
  } catch {
    // 忽略主题切换瞬时异常
  }
}

export function applyReaderPrefs({ fontSize, measure } = {}) {
  const root = document.documentElement;
  if (!root || !root.style) {
    return;
  }
  if (typeof fontSize === "number" && Number.isFinite(fontSize)) {
    const clamped = Math.min(24, Math.max(12, Math.round(fontSize)));
    root.style.setProperty("--sf-font-size", clamped + "px");
  }
  if (measure === "wide") {
    root.style.setProperty("--sf-measure", "1080px");
  } else if (measure === "standard") {
    root.style.setProperty("--sf-measure", "820px");
  }
}

export function scrollReaderToAnchor(rawHref) {
  if (!rawHref || !rawHref.startsWith("#")) {
    return false;
  }
  const article = getReaderContainer();
  if (!article) {
    return false;
  }
  const rawSlug = rawHref.slice(1);
  let slug;
  try {
    slug = decodeURIComponent(rawSlug).trim();
  } catch {
    slug = rawSlug.trim();
  }
  if (!slug) {
    const scroller = getReaderScroller();
    if (scroller) {
      scroller.scrollTo({ top: 0, behavior: "smooth" });
    }
    return true;
  }

  const candidates = [
    slug,
    "vditorAnchor-" + slug,
    slug.toLowerCase(),
  ];
  let target = null;
  for (const id of candidates) {
    target = document.getElementById(id);
    if (target && article.contains(target)) {
      break;
    }
    target = null;
  }

  if (!target) {
    const headings = article.querySelectorAll("h1,h2,h3,h4,h5,h6");
    const norm = slug.toLowerCase();
    for (const h of headings) {
      const textSlug = slugify(h.textContent || "");
      if (textSlug === norm || (h.textContent || "").trim().toLowerCase() === norm) {
        target = h;
        break;
      }
    }
  }

  if (!target) {
    return false;
  }
  target.scrollIntoView({ behavior: "smooth", block: "start" });
  return true;
}

export function getScrollRatio(el) {
  if (!el) {
    return 0;
  }
  const max = (el.scrollHeight || 0) - (el.clientHeight || 0);
  if (!Number.isFinite(max) || max <= 0) {
    return 0;
  }
  return Math.min(1, Math.max(0, el.scrollTop / max));
}

export function setScrollRatio(el, ratio) {
  if (!el || !Number.isFinite(ratio)) {
    return;
  }
  const max = (el.scrollHeight || 0) - (el.clientHeight || 0);
  if (max > 0) {
    el.scrollTop = Math.round(max * Math.min(1, Math.max(0, ratio)));
  }
}

function enhanceRenderedDom(article) {
  assignHeadingIds(article);
  enhanceCodeBlocks(article);
  enhanceImagesAndTasks(article);
}

function assignHeadingIds(article) {
  const headings = article.querySelectorAll("h1,h2,h3,h4,h5,h6");
  const seen = new Map();
  for (let i = 0; i < headings.length; i++) {
    const h = headings[i];
    if (h.id) {
      continue;
    }
    const base = slugify(h.textContent || "") || ("section-" + (i + 1));
    const count = seen.get(base) || 0;
    seen.set(base, count + 1);
    h.id = count === 0 ? base : `${base}-${count}`;
  }
}

function slugify(text) {
  return String(text || "")
    .trim()
    .toLowerCase()
    .replace(/[^\w\u4e00-\u9fa5\s-]/g, "")
    .replace(/\s+/g, "-")
    .replace(/-+/g, "-");
}

function enhanceCodeBlocks(article) {
  const pres = article.querySelectorAll("pre");
  for (const pre of pres) {
    if (pre.parentElement && pre.parentElement.classList.contains("sf-code-block")) {
      continue;
    }
    const code = pre.querySelector("code");
    if (!code) {
      continue;
    }

    const lang = detectCodeLanguage(code);
    if (DIAGRAM_LANGS.has(lang)) {
      continue;
    }

    const wrap = document.createElement("div");
    wrap.className = "sf-code-block";

    const bar = document.createElement("div");
    bar.className = "sf-code-bar";

    const langSpan = document.createElement("span");
    langSpan.className = "sf-code-lang";
    langSpan.textContent = lang || "code";

    const actions = document.createElement("div");
    actions.className = "sf-code-actions";

    const wrapBtn = document.createElement("button");
    wrapBtn.type = "button";
    wrapBtn.className = "sf-code-btn";
    wrapBtn.textContent = "折行";
    wrapBtn.title = "切换自动折行";
    wrapBtn.addEventListener("click", () => {
      const on = wrap.classList.toggle("is-wrap");
      wrapBtn.classList.toggle("is-active", on);
    });

    const copyBtn = document.createElement("button");
    copyBtn.type = "button";
    copyBtn.className = "sf-code-btn";
    copyBtn.textContent = "复制";
    copyBtn.title = "复制代码";
    copyBtn.addEventListener("click", () => copyCodeText(code, copyBtn));

    actions.appendChild(wrapBtn);
    actions.appendChild(copyBtn);
    bar.appendChild(langSpan);
    bar.appendChild(actions);

    if (pre.parentNode) {
      pre.parentNode.insertBefore(wrap, pre);
      wrap.appendChild(bar);
      wrap.appendChild(pre);
    }
  }
}

function detectCodeLanguage(code) {
  const cls = code.className || "";
  const match = cls.match(/language-([A-Za-z0-9_+#.-]+)/);
  if (match) {
    return match[1].toLowerCase();
  }
  return "";
}

async function copyCodeText(codeEl, btn) {
  const text = codeEl.textContent || "";
  let ok = false;
  try {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
      await navigator.clipboard.writeText(text);
      ok = true;
    }
  } catch {
    ok = false;
  }

  if (!ok) {
    try {
      const area = document.createElement("textarea");
      area.value = text;
      area.style.position = "fixed";
      area.style.opacity = "0";
      document.body.appendChild(area);
      area.select();
      ok = document.execCommand("copy");
      document.body.removeChild(area);
    } catch {
      ok = false;
    }
  }

  if (ok) {
    btn.textContent = "已复制";
    btn.classList.add("is-copied");
    setTimeout(() => {
      btn.textContent = "复制";
      btn.classList.remove("is-copied");
    }, 1500);
  }
}

function enhanceImagesAndTasks(article) {
  const imgs = article.querySelectorAll("img");
  for (const img of imgs) {
    if (!img.getAttribute("loading")) {
      img.setAttribute("loading", "lazy");
    }
  }

  const boxes = article.querySelectorAll('input[type="checkbox"]');
  for (const box of boxes) {
    box.disabled = true;
  }
}

export function extractCleanReaderHtml() {
  const article = getReaderContainer();
  if (!article) {
    return "";
  }
  const clone = article.cloneNode(true);
  const bars = clone.querySelectorAll ? clone.querySelectorAll(".sf-code-bar, .vditor-copy") : [];
  for (const b of bars) {
    if (b.parentNode) {
      b.parentNode.removeChild(b);
    }
  }
  const fm = document.getElementById("sfFrontMatter");
  const fmHtml = fm && !fm.hidden ? fm.outerHTML : "";
  return fmHtml + (clone.innerHTML || "");
}
