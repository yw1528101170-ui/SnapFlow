import { getEditorEditableHost, getEditorScroller } from "./editor.js";

let outlineTimer = null;
let headingCache = [];
let rowCache = [];
let activeHeading = -1;
let lastOutlineSignature = "";
let smoothScrollUntil = 0;
const collapsedIndices = new Set();
const collapsedKeys = new Set();

function isEditingMode() {
  return document.body.classList.contains("sf-editing");
}

function activeRoot() {
  if (isEditingMode()) {
    return getEditorEditableHost();
  }
  return document.getElementById("sfReader");
}

function activeScroller() {
  if (isEditingMode()) {
    return getEditorScroller();
  }
  return document.getElementById("sfReaderScroll");
}

function collectHeadings() {
  const root = activeRoot();
  if (!root) {
    return [];
  }
  const found = root.querySelectorAll("h1,h2,h3,h4,h5,h6");
  const list = [];
  for (let i = 0; i < found.length; i++) {
    const node = found[i];
    let parent = node.parentNode;
    let top = true;
    while (parent && parent !== root) {
      if (/^(BLOCKQUOTE|LI|TD|TH)$/.test(parent.tagName || "")) {
        top = false;
        break;
      }
      parent = parent.parentNode;
    }
    if (top) {
      list.push(node);
    }
  }
  return list;
}

function headingLabel(node) {
  const clone = node.cloneNode(true);
  if (clone.querySelectorAll) {
    const marks = clone.querySelectorAll('[class*="vditor-ir__marker"], .vditor-anchor');
    for (let i = 0; i < marks.length; i++) {
      if (marks[i].parentNode) {
        marks[i].parentNode.removeChild(marks[i]);
      }
    }
  }
  return (clone.textContent || "").replace(/#+$/, "").trim();
}

export function scheduleOutline() {
  if (!document.body.classList.contains("sf-outline-open")) {
    return;
  }
  if (outlineTimer) {
    clearTimeout(outlineTimer);
  }
  outlineTimer = setTimeout(buildOutline, 280);
}

export function buildOutline() {
  if (!document.body.classList.contains("sf-outline-open")) {
    return;
  }
  const list = document.getElementById("sfOutlineList");
  const count = document.getElementById("sfOutlineCount");
  if (!list) {
    return;
  }

  const nextHeadings = collectHeadings();
  const nextLevels = nextHeadings.map((n) => Math.min(6, Math.max(1, Number((n.tagName || "H1").slice(1)) || 1)));
  const nextLabels = nextHeadings.map((n) => headingLabel(n) || "（空标题）");
  const nextSignature = nextHeadings.length === 0
    ? "__empty__"
    : nextHeadings.map((_, idx) => `${nextLevels[idx]}:${nextLabels[idx]}`).join("\n");

  if (nextSignature === lastOutlineSignature && list.childElementCount > 0) {
    headingCache = nextHeadings;
    syncActiveHeading(true);
    return;
  }

  lastOutlineSignature = nextSignature;
  headingCache = nextHeadings;
  rowCache = [];
  collapsedIndices.clear();
  list.textContent = "";
  if (count) {
    count.textContent = String(headingCache.length);
  }

  if (!headingCache.length) {
    const empty = document.createElement("div");
    empty.className = "sf-outline-item sf-outline-empty";
    empty.textContent = "这篇文档还没有标题。";
    list.appendChild(empty);
    activeHeading = -1;
    return;
  }

  const levels = nextLevels;
  const seenCounts = new Map();

  for (let i = 0; i < headingCache.length; i++) {
    const level = levels[i];
    const hasChildren = i + 1 < levels.length && levels[i + 1] > level;
    const label = nextLabels[i];
    const baseKey = `${level}:${label}`;
    const occ = seenCounts.get(baseKey) || 0;
    seenCounts.set(baseKey, occ + 1);
    const key = `${baseKey}#${occ}`;
    const isCollapsed = hasChildren && collapsedKeys.has(key);
    if (isCollapsed) {
      collapsedIndices.add(i);
    }

    const row = document.createElement("div");
    row.className = "sf-outline-row";

    const toggle = document.createElement("button");
    toggle.type = "button";
    toggle.className = "sf-outline-toggle" + (hasChildren ? "" : " is-leaf");
    toggle.textContent = isCollapsed ? "▸" : "▾";
    toggle.title = "折叠/展开子标题";
    toggle.setAttribute("aria-label", isCollapsed ? `展开 ${label} 子标题` : `折叠 ${label} 子标题`);
    toggle.setAttribute("aria-expanded", hasChildren ? (isCollapsed ? "false" : "true") : "false");
    toggle.addEventListener("click", (e) => {
      e.stopPropagation();
      if (!hasChildren) {
        return;
      }
      if (collapsedIndices.has(i)) {
        collapsedIndices.delete(i);
        collapsedKeys.delete(key);
        toggle.textContent = "▾";
        toggle.setAttribute("aria-expanded", "true");
        toggle.setAttribute("aria-label", `折叠 ${label} 子标题`);
      } else {
        collapsedIndices.add(i);
        collapsedKeys.add(key);
        toggle.textContent = "▸";
        toggle.setAttribute("aria-expanded", "false");
        toggle.setAttribute("aria-label", `展开 ${label} 子标题`);
      }
      applyOutlineVisibility();
    });

    const item = document.createElement("button");
    item.type = "button";
    item.className = "sf-outline-item sf-outline-l" + level;
    item.textContent = label;
    item.title = label;
    item.addEventListener("click", () => scrollToHeading(i));

    row.appendChild(toggle);
    row.appendChild(item);
    list.appendChild(row);
    rowCache.push({ row, item, level, labelLower: label.toLowerCase() });
  }

  applyOutlineVisibility();
  activeHeading = -1;
  syncActiveHeading(true);
}

export function applyOutlineVisibility() {
  const filterInput = document.getElementById("sfOutlineFilter");
  const query = filterInput ? filterInput.value.trim().toLowerCase() : "";

  if (query) {
    for (const entry of rowCache) {
      entry.row.hidden = !entry.labelLower.includes(query);
    }
    return;
  }

  let hiddenUntilLevel = Infinity;
  for (let i = 0; i < rowCache.length; i++) {
    const entry = rowCache[i];
    if (entry.level <= hiddenUntilLevel) {
      hiddenUntilLevel = Infinity;
    }
    const hiddenByCollapse = entry.level > hiddenUntilLevel;
    entry.row.hidden = hiddenByCollapse;
    if (!hiddenByCollapse && collapsedIndices.has(i)) {
      hiddenUntilLevel = entry.level;
    }
  }
}

export function scrollToHeading(index) {
  const node = headingCache[index];
  if (!node) {
    return;
  }
  smoothScrollUntil = Date.now() + 500;
  node.scrollIntoView({ behavior: "smooth", block: "start" });
  activeHeading = index;
  paintActiveHeading();
}

function paintActiveHeading() {
  for (let i = 0; i < rowCache.length; i++) {
    const active = i === activeHeading;
    rowCache[i].item.classList.toggle("sf-outline-active", active);
    rowCache[i].item.setAttribute("aria-current", active ? "true" : "false");
  }
}

export function syncActiveHeading(force = false) {
  if (!headingCache.length || !document.body.classList.contains("sf-outline-open")) {
    return;
  }
  if (!force && Date.now() < smoothScrollUntil) {
    return;
  }
  const el = activeScroller();
  const base = el ? el.getBoundingClientRect().top : 0;
  let current = 0;
  for (let i = 0; i < headingCache.length; i++) {
    if (headingCache[i].getBoundingClientRect().top - base <= 96) {
      current = i;
    } else {
      break;
    }
  }
  if (current === activeHeading && !force) {
    return;
  }
  activeHeading = current;
  paintActiveHeading();
}

export function initOutlineEvents() {
  const filter = document.getElementById("sfOutlineFilter");
  if (filter) {
    filter.addEventListener("input", applyOutlineVisibility);
  }
}
